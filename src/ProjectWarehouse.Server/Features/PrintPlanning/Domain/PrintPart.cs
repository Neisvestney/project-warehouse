namespace ProjectWarehouse.Server.Features.PrintPlanning.Domain;

public sealed class PrintPart
{
    public const int NameMaxLength = 200;

    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
}
