using ProjectWarehouse.Server.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Domain;

public sealed class PrintProductRecipe
{
    public Guid Id { get; set; }
    public CatalogItem CatalogItem { get; set; } = null!;
    public List<PrintProductComponent> Components { get; set; } = [];
}

public sealed class PrintProductComponent
{
    public Guid RecipeId { get; set; }
    public Guid PartId { get; set; }
    public PrintPart Part { get; set; } = null!;
    public int Quantity { get; set; }
}
