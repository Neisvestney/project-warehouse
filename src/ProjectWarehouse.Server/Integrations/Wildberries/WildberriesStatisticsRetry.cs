using System.Globalization;
using System.Net;
using Microsoft.Extensions.Http.Resilience;

namespace ProjectWarehouse.Server.Integrations.Wildberries;

internal static class WildberriesStatisticsRetry
{
    private static readonly TimeSpan RefillInterval = TimeSpan.FromSeconds(61);

    public static void Configure(HttpStandardResilienceOptions options, int rateLimitAttempts)
    {
        var retry = options.Retry;
        var defaultAttempts = retry.MaxRetryAttempts;
        retry.MaxRetryAttempts = Math.Max(defaultAttempts, rateLimitAttempts);
        var isTransient = retry.ShouldHandle;
        retry.ShouldHandle = async args => args.Outcome.Result?.StatusCode == HttpStatusCode.TooManyRequests
            ? args.AttemptNumber < rateLimitAttempts
            : args.AttemptNumber < defaultAttempts && await isTransient(args);

        var defaultDelay = retry.DelayGenerator;
        retry.DelayGenerator = async args =>
        {
            var headerDelay = defaultDelay is null ? null : await defaultDelay(args);
            var response = args.Outcome.Result;
            return response?.StatusCode == HttpStatusCode.TooManyRequests
                ? GetDelay(response, headerDelay)
                : headerDelay;
        };

        var breaker = options.CircuitBreaker;
        var isFailure = breaker.ShouldHandle;
        breaker.ShouldHandle = async args => args.Outcome.Result?.StatusCode != HttpStatusCode.TooManyRequests
            && await isFailure(args);
        options.TotalRequestTimeout.Timeout += RefillInterval * rateLimitAttempts;
    }

    internal static TimeSpan GetDelay(HttpResponseMessage response, TimeSpan? retryAfter)
    {
        var delay = ReadSeconds(response, "X-Ratelimit-Retry")
            ?? ReadSeconds(response, "X-Ratelimit-Reset");
        if (retryAfter > delay.GetValueOrDefault())
            return retryAfter.Value;
        return delay ?? RefillInterval;
    }

    private static TimeSpan? ReadSeconds(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues(name, out var values)
            && int.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds > 0)
            return TimeSpan.FromSeconds(seconds);
        return null;
    }
}
