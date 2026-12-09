using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectWarehouse.Ops.Configuration;

namespace ProjectWarehouse.Ops.Registry;

/// Plain Distribution API, for registries without Harbor's management endpoints. The 401 carries
/// a WWW-Authenticate challenge naming a token service; the token is fetched and the call retried.
public sealed class DockerV2Client(RegistryConfig config, RegistryCredential? credential, HttpClient http)
    : IRegistryClient
{
    public async Task<IReadOnlyList<string>> ListTagsAsync(string image, CancellationToken cancellationToken)
    {
        var repository = $"{config.Project}/{image}";
        const int pageSize = 100;
        var endpoint = new Uri($"{config.Url.TrimEnd('/')}/v2/{repository}/tags/list?n={pageSize}");
        var tags = new List<string>();
        var visited = new HashSet<Uri>();
        var url = endpoint;
        string? token = null;
        while (true)
        {
            using var response = await SendAsync(url.AbsoluteUri, token, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized && token is null)
            {
                token = await AcquireTokenAsync(
                    response.Headers.WwwAuthenticate.FirstOrDefault(), repository, cancellationToken)
                    ?? throw new RegistryException(
                        $"{config.Host} requires authentication and issued no token. Run `docker login {config.Host}`.");
                continue;
            }

            if (response.StatusCode == HttpStatusCode.NotFound && url == endpoint)
                return tags;

            if (!response.IsSuccessStatusCode)
                throw new RegistryException($"{config.Host} returned {(int)response.StatusCode} for {url}.");

            var payload = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(payload);

            var previousCount = tags.Count;
            if (document.RootElement.TryGetProperty("tags", out var page) && page.ValueKind == JsonValueKind.Array)
            {
                foreach (var tag in page.EnumerateArray())
                {
                    if (tag.GetString() is { } name)
                        tags.Add(name);
                }
            }

            if (!visited.Add(url))
                throw new RegistryException($"{config.Host} repeated a tag page.");

            var nextLink = ReadNextLink(response);
            if (nextLink is null && tags.Count - previousCount < pageSize)
                return tags;

            var continuation = nextLink ?? $"{endpoint}&last={Uri.EscapeDataString(tags[^1])}";
            if (!Uri.TryCreate(url, continuation, out var next)
                || next.UserInfo.Length != 0
                || Uri.Compare(endpoint, next, UriComponents.SchemeAndServer, UriFormat.UriEscaped,
                    StringComparison.OrdinalIgnoreCase) != 0)
            {
                throw new RegistryException($"{config.Host} returned an invalid tag pagination link.");
            }

            url = next;
        }
    }

    private static string? ReadNextLink(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var links))
            return null;

        foreach (var link in links)
        {
            var match = Regex.Match(link, """<([^>]+)>\s*;\s*rel\s*=\s*(?:"next"|next)(?=\s*(?:[;,]|$))""",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (match.Success)
                return match.Groups[1].Value;
        }

        return null;
    }

    private async Task<HttpResponseMessage> SendAsync(
        string url, string? bearer, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        else if (credential is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Basic(credential));

        return await http.SendAsync(request, cancellationToken);
    }

    private async Task<string?> AcquireTokenAsync(
        AuthenticationHeaderValue? challenge, string repository, CancellationToken cancellationToken)
    {
        if (challenge?.Parameter is null
            || !challenge.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parameters = ParseChallenge(challenge.Parameter);
        if (!parameters.TryGetValue("realm", out var realm))
            return null;

        var query = new List<string>();
        if (parameters.TryGetValue("service", out var service))
            query.Add($"service={Uri.EscapeDataString(service)}");

        query.Add($"scope={Uri.EscapeDataString($"repository:{repository}:pull")}");

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{realm}?{string.Join('&', query)}");
        if (credential is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Basic(credential));

        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));

        foreach (var name in new[] { "token", "access_token" })
        {
            if (document.RootElement.TryGetProperty(name, out var value) && value.GetString() is { } token)
                return token;
        }

        return null;
    }

    private static Dictionary<string, string> ParseChallenge(string parameter)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in parameter.Split(','))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
                continue;

            values[part[..separator].Trim()] = part[(separator + 1)..].Trim().Trim('"');
        }

        return values;
    }

    private static string Basic(RegistryCredential credential) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credential.Username}:{credential.Secret}"));
}
