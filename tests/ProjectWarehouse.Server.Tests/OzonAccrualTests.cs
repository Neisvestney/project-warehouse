using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Neisvestney.Marketplaces.Ozon;
using ProjectWarehouse.Server.Infrastructure.Marketplaces;
using ProjectWarehouse.Server.Integrations.Abstractions;
using ProjectWarehouse.Server.Integrations.Ozon;
using Category = ProjectWarehouse.Server.Domain.MarketplaceAccrualCategory;
using Product = Neisvestney.Marketplaces.Ozon.GetFinanceAccrualByDayResponseAccrualPostingProduct;

namespace ProjectWarehouse.Server.Tests;

public class OzonAccrualTests
{
    private readonly OzonClient client = new(null!, null!, Options.Create(new MarketplacesOptions()),
        NullLogger<OzonClient>.Instance);

    [Theory]
    [InlineData("100", "-20", "5", "85", 105)]
    [InlineData("-100", "20", "-5", "-85", -105)]
    [InlineData("105", "-20", "5", "85", 105)]
    [InlineData("100", "-20", "5", "87", 100)]
    public void SaleIncludesBonusOnlyForMatchingDifference(
        string sale, string commission, string bonus, string total, int expectedSale)
    {
        var lines = Parse(total, CreateProduct(1, sale, commission, bonus));

        Assert.Equal((decimal)expectedSale, Assert.Single(lines, line => line.Category == Category.Sale).Amount);
        Assert.Equal(decimal.Parse(commission), Assert.Single(lines, line => line.Category == Category.Commission).Amount);
        Assert.Equal(2, lines.Count);
    }

    [Fact]
    public void DoesNotAddBonusInAnotherCurrency()
    {
        var product = CreateProduct(1, "100", "-20", "5");
        product.Commission!.Bonus!.Currency = "USD";
        Assert.Equal(80m, Parse("85", product).Sum(line => line.Amount));
    }

    [Fact]
    public void MatchingTotalAddsEachBonusToItsOwnSku()
    {
        var lines = Parse("253", CreateProduct(1, "100", "-20", "5"), CreateProduct(2, "200", "-40", "8"));

        var sales = lines.Where(line => line.Category == Category.Sale).ToDictionary(line => line.Sku!, line => line.Amount);
        Assert.Equal(105m, sales["1"]);
        Assert.Equal(208m, sales["2"]);
        Assert.Equal(253m, lines.Sum(line => line.Amount));
    }

    [Theory]
    [InlineData(139, Category.Penalty)]
    [InlineData(142, Category.Logistics)]
    [InlineData(143, Category.ReturnLogistics)]
    public void MapsAccrualType(int type, Category expected)
    {
        Assert.Equal(expected, OzonAccrualTypes.CategoryOf(type));
    }

    private static Product CreateProduct(long sku, string sale, string commission, string bonus) => new()
    {
        Sku = sku,
        Commission = new()
        {
            Sale_amount = new() { Amount = sale, Currency = "RUB" },
            Commission = new() { Amount = commission, Currency = "RUB" },
            Bonus = new() { Amount = bonus, Currency = "RUB" },
        },
    };

    private IReadOnlyList<ExternalAccrualLine> Parse(
        string total, params Product[] products) =>
        client.ToExternalAccrual(new()
        {
            Accrual_id = 1,
            Date = "2026-01-01",
            Total_amount = new() { Amount = total, Currency = "RUB" },
            Posting = new() { Products = products },
        })!.Lines;
}
