using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Neisvestney.Marketplaces.Wildberries;
using ProjectWarehouse.Server.Infrastructure.Marketplaces;
using ProjectWarehouse.Server.Integrations.Wildberries;
using Options = Microsoft.Extensions.Options.Options;

namespace ProjectWarehouse.Server.Tests;

public class WildberriesLabelTests
{
    [Fact]
    public async Task GetStickers_KeepsBarcodeAndPrintedStickerNumberSeparate()
    {
        using var handler = new StickerHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://wildberries.test/") };
        var client = new WildberriesClient(new WildberriesCommonClient(http), new WildberriesContentClient(http),
            new WildberriesMarketplaceClient(http), new WildberriesSellerAnalyticsClient(http),
            new WildberriesFinanceClient(http), new WildberriesStatisticsClient(http),
            Options.Create(new MarketplacesOptions()), NullLogger<WildberriesClient>.Instance);

        var document = await client.GetStickersAsync(["5346346"], default);

        Assert.Empty(document.Unreadable);
        var label = Assert.Single(document.Pages!);
        Assert.Equal("!uKEtQZVx", label.Barcode);
        Assert.Equal("2316489753", label.LabelNumber);
    }

    private sealed class StickerHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/api/v3/orders/stickers", request.RequestUri!.AbsolutePath);
            const string body = """
                {"stickers":[{"orderId":5346346,"partA":"231648","partB":"9753","barcode":"!uKEtQZVx",
                "file":"iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAC0lEQVR4nGNgQAYAAA4AAamRc7EAAAAASUVORK5CYII="}]}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
