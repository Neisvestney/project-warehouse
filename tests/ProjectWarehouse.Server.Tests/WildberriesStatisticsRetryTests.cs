using System.Net;
using Microsoft.Extensions.Http.Resilience;
using ProjectWarehouse.Server.Integrations.Wildberries;

namespace ProjectWarehouse.Server.Tests;

public class WildberriesStatisticsRetryTests
{
    [Theory]
    [InlineData(null, null, null, 61)]
    [InlineData("invalid", "-1", null, 61)]
    [InlineData("0", "24", null, 24)]
    [InlineData("12", "60", null, 12)]
    [InlineData("12", "60", 30, 30)]
    [InlineData("90", null, 30, 90)]
    [InlineData(null, null, 20, 20)]
    public void RateLimitDelayRespectsRecoveryHeaders(string? retry, string? reset, int? retryAfter, int expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        if (retry != null)
            response.Headers.Add("X-Ratelimit-Retry", retry);
        if (reset != null)
            response.Headers.Add("X-Ratelimit-Reset", reset);

        var delay = WildberriesStatisticsRetry.GetDelay(response,
            retryAfter.HasValue ? TimeSpan.FromSeconds(retryAfter.Value) : null);

        Assert.Equal(TimeSpan.FromSeconds(expected), delay);
    }

    [Fact]
    public void TotalTimeoutIncludesAllFallbackDelays()
    {
        var options = new HttpStandardResilienceOptions();
        var original = options.TotalRequestTimeout.Timeout;
        WildberriesStatisticsRetry.Configure(options, 5);
        Assert.Equal(original + TimeSpan.FromSeconds(305), options.TotalRequestTimeout.Timeout);
        Assert.Equal(5, options.Retry.MaxRetryAttempts);
    }
}
