using System.ComponentModel.DataAnnotations;

namespace ProjectWarehouse.Server.Models.Orders;

/// <summary>How the merged label stack is ordered.</summary>
public enum OrderLabelsGrouping
{
    /// <summary>The order the caller listed — the printed stack matches the list on screen.</summary>
    None = 0,

    /// <summary>Orders with the same set of articles print back to back.</summary>
    Article = 1,

    /// <summary>Orders split by marketplace account (by name), then grouped by articles within each.</summary>
    AccountArticle = 2,
}

public class OrderLabelsRequest
{
    public IReadOnlyList<Guid> OrderIds { get; init; } = [];

    public OrderLabelsGrouping Grouping { get; init; } = OrderLabelsGrouping.None;

    /// <summary>Refetch every label from the marketplace, ignoring and replacing the stored one.</summary>
    public bool ForceRegenerate { get; init; }

    /// <summary>Stamp the account's short name (its full name when unset) above the articles.</summary>
    public bool PrintAccountName { get; init; }

    public bool PrintArticle { get; init; } = true;

    /// <summary>Use the fixed-size article layout on Ozon ScanIt labels.</summary>
    public bool SmallArticle { get; init; }

    /// <summary>Number of consecutive copies of each label page.</summary>
    [Range(1, 200)]
    public int Copies { get; init; } = 1;
}
