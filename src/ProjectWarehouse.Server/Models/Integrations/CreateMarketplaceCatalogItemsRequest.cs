using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Domain;

namespace ProjectWarehouse.Server.Models.Integrations;

public class CreateMarketplaceCatalogItemsRequest
{
    [JsonRequired, Required, MinLength(1)]
    public IReadOnlyList<CreateMarketplaceCatalogItemRequest> Items { get; init; } = [];
}

public class CreateMarketplaceCatalogItemRequest
{
    [JsonRequired]
    public Guid CardId { get; init; }

    [JsonRequired]
    public CatalogItemType Type { get; init; }

    [JsonRequired, Required]
    public string Name { get; init; } = null!;

    [JsonRequired, Required]
    public string Article { get; init; } = null!;

    public string? Barcode { get; init; }
}
