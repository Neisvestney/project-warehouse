using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;

if (args is ["--help"] or ["-h"])
{
    Console.WriteLine("Usage: ProjectWarehouse.FlashForgeEmulator [--config <path>]");
    return;
}

var options = args switch
{
    [] => new EmulatorOptions([new()]),
    ["--config", var path] => JsonSerializer.Deserialize<EmulatorOptions>(
        await File.ReadAllTextAsync(path), JsonSerializerOptions.Web),
    _ => throw new ArgumentException("Expected --config <path> or --help."),
};

if (options?.Printers is not { Length: > 0 } configured || configured.Any(printer => printer is null) ||
    configured.Select(printer => printer.SerialNumber).Distinct(StringComparer.Ordinal).Count() != configured.Length)
    throw new InvalidOperationException("Configure at least one printer with unique serial numbers and IP addresses.");

var printers = new Dictionary<IPAddress, Printer>();
foreach (var printer in configured)
    if (!printers.TryAdd(printer.Validate(), new Printer(printer)))
        throw new InvalidOperationException($"Duplicate emulator printer IP '{printer.Ip}'.");

var builder = WebApplication.CreateBuilder();
builder.Services.AddHostedService(services => new Discovery(printers, services.GetRequiredService<ILogger<Discovery>>()));
builder.WebHost.ConfigureKestrel(server =>
{
    server.AddServerHeader = false;
    server.Limits.MaxRequestBodySize = PrinterHttp.MaxFileBytes + 65536;
    server.Limits.MinRequestBodyDataRate = null;
    foreach (var address in printers.Keys)
        server.Listen(address, 8898, endpoint => endpoint.Protocols = HttpProtocols.Http1);
});

var app = builder.Build();
app.MapPost("/{operation}", (string operation, HttpContext context) =>
    PrinterHttp.HandleAsync(printers[context.Connection.LocalIpAddress!], operation, context));
app.MapPost("/emulator/stats", (Delegate)((HttpContext context) =>
    PrinterHttp.HandleAsync(printers[context.Connection.LocalIpAddress!], "stats", context)));

await app.RunAsync();
