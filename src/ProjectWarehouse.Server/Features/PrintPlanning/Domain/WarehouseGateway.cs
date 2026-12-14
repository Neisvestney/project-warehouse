namespace ProjectWarehouse.Server.Features.PrintPlanning.Domain;

public sealed class WarehouseGateway
{
    public const int NameMaxLength = 100;

    public Guid Id { get; init; }
    public Guid WarehouseId { get; init; }
    public string Name { get; init; } = null!;
    public string TokenHash { get; init; } = null!;
    public DateTime? DisconnectedAt { get; set; }
}
