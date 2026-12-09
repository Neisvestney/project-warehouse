using ProjectWarehouse.Ops.Configuration;
using ProjectWarehouse.Ops.Infrastructure.Docker;
using ProjectWarehouse.Ops.Registry;

namespace ProjectWarehouse.Ops.Services;

public sealed record ReleaseCandidate(
    string ServiceName,
    ServiceConfig Service,
    IReadOnlyList<string> Tags,
    string? RegistryError);

public sealed record ReleaseItem(string ServiceName, ServiceConfig Service, ImageVersion Version)
{
    public string Reference(RegistryConfig registry) =>
        $"{registry.ImagePrefix}/{Service.Image}:{Version}";
}

public sealed class ReleaseService(RegistryConfig registry, IRegistryClient client, DockerCli docker)
{
    public async Task<IReadOnlyList<ReleaseCandidate>> SurveyAsync(
        IEnumerable<KeyValuePair<string, ServiceConfig>> services,
        CancellationToken cancellationToken)
    {
        var candidates = new List<ReleaseCandidate>();

        foreach (var (name, service) in services)
        {
            try
            {
                var tags = await client.ListTagsAsync(service.Image, cancellationToken);
                candidates.Add(new ReleaseCandidate(name, service, tags, null));
            }
            catch (Exception ex) when (ex is RegistryException or HttpRequestException)
            {
                candidates.Add(new ReleaseCandidate(name, service, [], ex.Message));
            }
        }

        return candidates;
    }

    public async Task EnsureTagAvailableAsync(ReleaseItem item, CancellationToken cancellationToken)
    {
        var tags = await client.ListTagsAsync(item.Service.Image, cancellationToken);
        if (tags.Contains(item.Version.Tag, StringComparer.Ordinal))
            throw new ReleaseException($"Tag {item.Reference(registry)} already exists.");
    }

    public async Task BuildAsync(ReleaseItem item, CancellationToken cancellationToken)
    {
        var buildArgs = new Dictionary<string, string>(item.Service.BuildArgs, StringComparer.Ordinal);

        if (item.Service.VersionBuildArg is { } versionArg)
            buildArgs[versionArg] = item.Version.ToString();

        var exitCode = await docker.BuildAsync(
            item.Service.Dockerfile,
            item.Service.Context,
            [item.Reference(registry)],
            buildArgs,
            cancellationToken);

        if (exitCode != 0)
            throw new ReleaseException($"docker build failed for {item.ServiceName}.");
    }

    public async Task PushAsync(ReleaseItem item, CancellationToken cancellationToken)
    {
        await EnsureTagAvailableAsync(item, cancellationToken);
        var reference = item.Reference(registry);
        var exitCode = await docker.PushAsync(reference, cancellationToken);

        if (exitCode != 0)
            throw new ReleaseException($"docker push failed for {reference}.");
    }
}

public sealed class ReleaseException(string message) : Exception(message);
