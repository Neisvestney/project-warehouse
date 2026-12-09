using System.ComponentModel;
using ProjectWarehouse.Ops.Configuration;
using ProjectWarehouse.Ops.Infrastructure.Docker;
using ProjectWarehouse.Ops.Registry;
using ProjectWarehouse.Ops.Services;
using ProjectWarehouse.Ops.Ui;
using Spectre.Console;
using Spectre.Console.Cli;

namespace ProjectWarehouse.Ops.Commands;

public sealed class ReleaseSettings : OpsSettings
{
    [CommandOption("-r|--registry <NAME>")]
    [Description("Registry to push to. Prompted when the config defines more than one.")]
    public string? Registry { get; init; }

    [CommandOption("-s|--service <NAME>")]
    [Description("Service to release; repeatable. Prompted when omitted.")]
    public string[] Services { get; init; } = [];

    [CommandOption("--version <VERSION>")]
    [Description("Exact CalVer (YYYY.M.D.N) for every selected service.")]
    public string? Version { get; init; }

    [CommandOption("-y|--yes")]
    [Description("Skip the final confirmation.")]
    public bool Yes { get; init; }
}

public sealed class ReleaseCommand : AsyncCommand<ReleaseSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, ReleaseSettings settings, CancellationToken cancellationToken)
    {
        var loaded = ConfigLoading.LoadOrReport(settings);
        if (loaded is null)
            return 1;

        if (!CheckNonInteractive(loaded.Config, settings))
            return 1;

        var picked = RegistryPicker.Pick(loaded.Config, settings.Registry);
        if (picked is not { } registry)
            return 1;

        var selected = SelectServices(loaded.Config, settings);
        if (selected is null)
            return 1;

        if (!TryReadVersion(settings.Version, out var version))
            return 1;

        using var registries = new RegistryClientFactory();
        registries.Prepare(registry.Value);

        var docker = new DockerCli(loaded.ProjectDir);
        if (!await docker.IsAvailableAsync(cancellationToken))
        {
            AnsiConsole.MarkupLine("[red]docker is not reachable. Is the daemon running?[/]");
            return 1;
        }

        var service = new ReleaseService(registry.Value, registries.Create(registry.Value), docker);

        var candidates = await Working.RunAsync(
            "Reading published tags", () => service.SurveyAsync(selected, cancellationToken));

        var items = BuildPlan(candidates, version);
        if (items.Count == 0)
            return 1;

        RenderPlan(registry.Value, candidates, items);

        if (!settings.Yes && !AnsiConsole.Confirm("Build and push?"))
            return 0;

        var exitCode = await RunAsync(service, items, cancellationToken);
        if (exitCode == 0)
            Echo(settings, registry.Key, items);

        return exitCode;
    }

    /// Without a terminal every prompt dies on the same unhelpful read error, so the missing
    /// options are named up front instead.
    private static bool CheckNonInteractive(OpsConfig config, ReleaseSettings settings)
    {
        if (AnsiConsole.Profile.Capabilities.Interactive)
            return true;

        var missing = new List<string>();

        if (settings.Registry is null && config.Registries.Count > 1)
            missing.Add("--registry");

        if (settings.Services.Length == 0 && config.Services.Count > 1)
            missing.Add("--service");

        if (!settings.Yes)
            missing.Add("--yes");

        if (missing.Count == 0)
            return true;

        AnsiConsole.MarkupLineInterpolated(
            $"[red]No terminal to prompt on. Pass {string.Join(", ", missing)}.[/]");

        return false;
    }

    private static List<KeyValuePair<string, ServiceConfig>>? SelectServices(
        OpsConfig config, ReleaseSettings settings)
    {
        if (config.Services.Count == 0)
        {
            AnsiConsole.MarkupLine("[red]No services defined.[/]");
            return null;
        }

        if (settings.Services.Length > 0)
        {
            var chosen = new List<KeyValuePair<string, ServiceConfig>>();
            foreach (var name in settings.Services.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!config.Services.TryGetValue(name, out var service))
                {
                    AnsiConsole.MarkupLineInterpolated($"[red]Unknown service '{name}'.[/]");
                    return null;
                }

                chosen.Add(new KeyValuePair<string, ServiceConfig>(name, service));
            }

            Chosen.ShowText("services", string.Join(", ", settings.Services));
            return chosen;
        }

        if (config.Services.Count == 1)
        {
            var only = config.Services.First();
            Chosen.ShowText("services", only.Key);
            return [only];
        }

        var names = AnsiConsole.Prompt(
            new MultiSelectionPrompt<string>()
                .Title("Services to release")
                .NotRequired()
                .AddChoices(config.Services.Keys)
                .Select(config.Services.Keys.First()));

        if (names.Count == 0)
            return null;

        Chosen.ShowText("services", string.Join(", ", names));
        return names
            .Select(name => new KeyValuePair<string, ServiceConfig>(name, config.Services[name]))
            .ToList();
    }

    internal static List<ReleaseItem> BuildPlan(
        IReadOnlyList<ReleaseCandidate> candidates, ImageVersion? exact)
    {
        var items = new List<ReleaseItem>();
        var references = new HashSet<(string Image, string Tag)>();
        var day = DateOnly.FromDateTime(DateTime.UtcNow);

        foreach (var candidate in candidates)
        {
            if (candidate.RegistryError is { } error)
            {
                AnsiConsole.MarkupLineInterpolated(
                    $"[red]{candidate.ServiceName}: {error}[/]");
                return [];
            }

            var version = exact ?? ImageVersion.Next(candidate.Tags, day);
            if (version is not { } next)
            {
                AnsiConsole.MarkupLineInterpolated(
                    $"[red]{candidate.ServiceName}: no CalVer sequence numbers left for {day:yyyy-MM-dd} UTC.[/]");
                return [];
            }

            if (candidate.Tags.Contains(next.Tag, StringComparer.Ordinal)
                || !references.Add((candidate.Service.Image, next.Tag)))
            {
                AnsiConsole.MarkupLineInterpolated(
                    $"[red]{candidate.ServiceName}: tag {candidate.Service.Image}:{next} already exists or is planned twice.[/]");
                return [];
            }

            Chosen.ShowText("version", $"{candidate.ServiceName} {next}");
            items.Add(new ReleaseItem(candidate.ServiceName, candidate.Service, next));
        }

        return items;
    }

    internal static bool TryReadVersion(string? tag, out ImageVersion? version)
    {
        version = null;
        if (tag is null)
            return true;
        if (ImageVersion.TryParse(tag, out var parsed) && parsed.IsCalVer)
        {
            version = parsed;
            return true;
        }

        AnsiConsole.MarkupLineInterpolated(
            $"[red]'{tag}' must be YYYY.M.D.N with a valid date and a sequence from 1 to {ImageVersion.MaxSequence}.[/]");
        return false;
    }

    internal static void RenderPlan(
        RegistryConfig registry, IReadOnlyList<ReleaseCandidate> candidates, IReadOnlyList<ReleaseItem> items)
    {
        var current = candidates.ToDictionary(candidate => candidate.ServiceName);
        var table = new Table().Border(TableBorder.Rounded).Title("[grey]plan[/]");
        table.AddColumns("service", "current", "next", "reference");

        foreach (var item in items)
        {
            table.AddRow(
                item.ServiceName,
                ImageVersion.Latest(current[item.ServiceName].Tags)?.ToString() ?? "[grey]—[/]",
                $"[green]{item.Version}[/]",
                $"[grey]{Markup.Escape(item.Reference(registry))}[/]");
        }

        AnsiConsole.Write(table);
    }

    internal static async Task<int> RunAsync(
        ReleaseService service, IReadOnlyList<ReleaseItem> items, CancellationToken cancellationToken)
    {
        try
        {
            using var releaseLock = File.Open(
                Path.Combine(Path.GetTempPath(), "pwops-release.lock"), FileMode.OpenOrCreate,
                FileAccess.Write, FileShare.None);

            foreach (var item in items)
                await service.EnsureTagAvailableAsync(item, cancellationToken);

            // Both steps write to the terminal themselves — docker's own display is the log, and
            // anything of ours redrawing the same screen would fight it.
            foreach (var item in items)
            {
                AnsiConsole.MarkupLineInterpolated($"\n[grey]{item.ServiceName} · build[/]");
                await service.BuildAsync(item, cancellationToken);

                AnsiConsole.MarkupLineInterpolated($"\n[grey]{item.ServiceName} · push[/]");
                await service.PushAsync(item, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is ReleaseException or RegistryException or HttpRequestException
            or IOException or UnauthorizedAccessException)
        {
            AnsiConsole.MarkupLineInterpolated($"[red]{ex.Message}[/]");
            return 1;
        }

        AnsiConsole.WriteLine();
        foreach (var item in items)
            AnsiConsole.MarkupLineInterpolated($"[green]pushed[/] {item.ServiceName} {item.Version}");

        return 0;
    }

    private static void Echo(
        ReleaseSettings settings, string registryName, IReadOnlyList<ReleaseItem> items)
    {
        var parts = new List<string?> { "release", "--registry", registryName };

        foreach (var item in items)
            parts.AddRange(["--service", item.ServiceName]);

        parts.Add("--yes");
        CommandEcho.Suggest(settings, [.. parts]);
    }

}
