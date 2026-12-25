using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Neisvestney.Marketplaces.Wildberries;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure.Marketplaces;
using ProjectWarehouse.Server.Integrations.Abstractions;
using ProjectWarehouse.Server.Integrations.Ozon;
using ProjectWarehouse.Server.Integrations.Wildberries;
using Options = Microsoft.Extensions.Options.Options;

namespace ProjectWarehouse.Server.Tests;

public class WildberriesSnapshotTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportAndCatchUpShareStatisticsAndCardsOnlyWithinOneRun(bool syncCardsFirst)
    {
        using var handler = new Handler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://wildberries.test/") };
        var context = new MarketplaceRequestContext();
        var client = new WildberriesClient(new WildberriesCommonClient(http), new WildberriesContentClient(http),
            new WildberriesMarketplaceClient(http), new WildberriesSellerAnalyticsClient(http),
            new WildberriesFinanceClient(http), new WildberriesStatisticsClient(http),
            Options.Create(new MarketplacesOptions()), NullLogger<WildberriesClient>.Instance, context);
        var provider = new WildberriesMarketplaceProvider(client, context,
            NullLogger<WildberriesMarketplaceProvider>.Instance);
        var now = DateTime.UtcNow;
        var query = new ExternalPostingQuery(ExternalPostingScheme.Fbo, now.AddDays(-2), now);
        var ct = CancellationToken.None;
        for (var run = 1; run <= 2; run++)
        {
            var credentials = new MarketplaceCredentials(null, "test");
            if (syncCardsFirst)
                await foreach (var page in provider.FetchCardsAsync(credentials, ct))
                    Assert.NotEmpty(page);
            var postings = new List<ExternalPosting>();
            await foreach (var page in provider.FetchPostingsAsync(credentials, query, ct))
                postings.AddRange(page);
            Assert.Equal("new", Assert.Single(postings).PostingNumber);
            var statuses = await provider.FetchPostingStatusesAsync(credentials, ["old"], ExternalPostingScheme.Fbo, ct);
            Assert.Equal(MarketplaceOrderStatus.Delivered, Assert.Single(statuses).Status);
            await provider.FetchPostingStatusesAsync(credentials, ["new"], ExternalPostingScheme.Fbo, ct);
            await foreach (var page in provider.FetchReturnsAsync(credentials,
                               ExternalReturnQuery.ByPeriod(ExternalReturnDateKind.StatusChanged, query.Since, now), ct))
                Assert.Single(page);
            Assert.Equal(run, handler.Calls["orders"]);
            Assert.Equal(run, handler.Calls["sales"]);
            Assert.Equal(run, handler.Calls["list"]);
            Assert.Equal(run, handler.Calls["trash"]);
            Assert.Equal(run, handler.Calls["item-returns"]);
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public Dictionary<string, int> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var method = uri.Segments[^1];
            Calls[method] = Calls.GetValueOrDefault(method) + 1;
            var now = DateTime.UtcNow.AddHours(3);
            if (method is "orders" or "sales")
            {
                var from = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query)["dateFrom"];
                var parsed = DateTime.Parse(from.ToString(), System.Globalization.CultureInfo.InvariantCulture);
                Assert.InRange(parsed, now.AddDays(-90).AddMinutes(-1), now.AddDays(-90));
            }
            var body = method switch
            {
                "orders" => $$"""
                    [{"srid":"new","warehouseType":"Склад WB","date":"{{now.AddDays(-1):s}}"},
                     {"srid":"old","warehouseType":"Склад WB","date":"{{now.AddDays(-30):s}}"}]
                    """,
                "sales" => """[{"srid":"old","saleID":"S1"}]""",
                "list" or "trash" => """{"cards":[]}""",
                "item-returns" => """{"count":1,"report":[{"srid":"old","orderDt":"2026-07-10","returnStatus":"Issued"}]}""",
                _ => throw new InvalidOperationException(method),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
