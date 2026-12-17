using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Infrastructure;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed record PrintPartDto(Guid Id, string Name) : IHasIdentity;

public sealed record PrintPartQuantityDto(Guid PartId, string PartName, int Quantity);

public sealed record PrintProductRecipeDto(
    Guid Id, string CatalogItemName, IReadOnlyList<PrintPartQuantityDto> Components) : IHasIdentity
{
    public static Expression<Func<PrintProductRecipe, PrintProductRecipeDto>> Projection { get; } =
        recipe => new PrintProductRecipeDto(recipe.Id, recipe.CatalogItem.FullName,
            recipe.Components.OrderBy(component => component.Part.Name).ThenBy(component => component.PartId)
                .Select(component => new PrintPartQuantityDto(component.PartId, component.Part.Name, component.Quantity))
                .ToList());
}

public sealed record PrintPlateDto(Guid Id, string Name, bool IsDisabled) : IHasIdentity
{
    public static Expression<Func<PrintPlate, PrintPlateDto>> Projection { get; } =
        plate => new PrintPlateDto(plate.Id, plate.Name, plate.IsDisabled);

    public static PrintPlateDto From(PrintPlate plate) => new(plate.Id, plate.Name, plate.IsDisabled);
}

public sealed record PrintPlateDetailsDto(Guid Id, string Name, bool IsDisabled, bool HasActiveVersion);

public sealed record PrintPrinterOption(Guid Id, string Name, PrinterType Type);

public sealed record PrintPlateVersionDto(
    Guid Id,
    Guid PlateId,
    string PlateName,
    int Number,
    string FileName,
    string Sha256,
    int? DurationMinutes,
    PrintGCodeMetadata? GCodeMetadata,
    DateTime? PublishedAt,
    DateTime? RetiredAt,
    bool AnyPrinter,
    IReadOnlyList<PrintPartQuantityDto> Outputs,
    IReadOnlyList<PrintPrinterOption> CompatiblePrinters) : IHasIdentity
{
    public static PrintPlateVersionDto From(PrintPlateVersion version, IReadOnlySet<Guid>? visiblePrinters = null) =>
        new(version.Id, version.PlateId, version.Plate.Name, version.Number, version.File.OriginalFileName,
            version.Sha256, version.DurationMinutes, version.GCodeMetadata, version.PublishedAt, version.RetiredAt, version.AnyPrinter,
            version.Outputs.OrderBy(output => output.Part.Name).ThenBy(output => output.PartId)
                .Select(output => new PrintPartQuantityDto(output.PartId, output.Part.Name, output.Quantity)).ToList(),
            version.CompatiblePrinters
                .Where(compatibility => visiblePrinters is null || visiblePrinters.Contains(compatibility.PrinterId))
                .OrderBy(compatibility => compatibility.Printer.Name).ThenBy(compatibility => compatibility.PrinterId)
                .Select(compatibility => new PrintPrinterOption(compatibility.PrinterId, compatibility.Printer.Name,
                    compatibility.Printer.Type)).ToList());
}

public sealed class SavePrintPartRequest
{
    [JsonRequired, Required, MaxLength(PrintPart.NameMaxLength)]
    public string Name { get; init; } = null!;
}

public sealed class CreatePrintPlateRequest
{
    [JsonRequired, Required, MaxLength(PrintPlate.NameMaxLength)]
    public string Name { get; init; } = null!;
}

public sealed record SetPrintPlateDisabledRequest([property: JsonRequired] bool IsDisabled);

public sealed class PrintPartQuantityRequest
{
    [JsonRequired]
    public Guid PartId { get; init; }

    [JsonRequired, Range(1, int.MaxValue)]
    public int Quantity { get; init; }
}

public sealed class SavePrintProductRecipeRequest
{
    [JsonRequired, Required, MinLength(1), MaxLength(200)]
    public PrintPartQuantityRequest[] Components { get; init; } = null!;
}

public sealed class SavePrintPlateVersionRequest
{
    [JsonRequired, Range(1, 525_600)]
    public int DurationMinutes { get; init; }

    [JsonRequired, Required, MinLength(1), MaxLength(200)]
    public PrintPartQuantityRequest[] Outputs { get; init; } = null!;

    [JsonRequired]
    public bool AnyPrinter { get; init; }

    [JsonRequired, Required, MaxLength(200)]
    public Guid[] CompatiblePrinterIds { get; init; } = null!;
}

public sealed record PrintVersionOption(
    Guid Id, string PlateName, int Number, int DurationMinutes, string FileName, IReadOnlyList<PrintPartQuantityDto> Outputs,
    PrintGCodeMetadata? GCodeMetadata, int? TransferMinutes);
