using ProjectWarehouse.Server.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Domain;

public sealed class PrintPlate
{
    public const int NameMaxLength = 200;

    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
    public bool IsDisabled { get; set; }
    public int LastVersionNumber { get; set; }
    public List<PrintPlateVersion> Versions { get; set; } = [];
}

public sealed class PrintPlateVersion
{
    public Guid Id { get; set; }
    public Guid PlateId { get; set; }
    public PrintPlate Plate { get; set; } = null!;
    public int Number { get; set; }
    public Guid FileId { get; set; }
    public DataFile File { get; set; } = null!;
    public string Sha256 { get; set; } = null!;
    public PrintGCodeMetadata? GCodeMetadata { get; set; }
    public int? DurationMinutes { get; set; }
    public bool AnyPrinter { get; set; }
    public DateTime? PublishedAt { get; set; }
    public DateTime? RetiredAt { get; set; }
    public List<PrintPlateOutput> Outputs { get; set; } = [];
    public List<PrintPlatePrinter> CompatiblePrinters { get; set; } = [];
}

public sealed class PrintPlateOutput
{
    public Guid VersionId { get; set; }
    public Guid PartId { get; set; }
    public PrintPart Part { get; set; } = null!;
    public int Quantity { get; set; }
}

public sealed class PrintPlatePrinter
{
    public Guid VersionId { get; set; }
    public Guid PrinterId { get; set; }
    public Printer Printer { get; set; } = null!;
}
