using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Models.Orders;

namespace ProjectWarehouse.Server.Services;

/// <summary>
/// Either the whole print job or nothing. A batch of 30 quietly arriving with 28 labels means two
/// unshipped boxes, so an unready posting fails the request instead of trimming the file.
/// </summary>
/// <param name="Pdf">Merged document in the requested order; null when something blocked the job.</param>
/// <param name="NotReadyPostingNumbers">Postings the marketplace has not printed yet.</param>
/// <param name="NonMarketplaceOrderIds">Requested orders that are not marketplace orders at all.</param>
/// <param name="NotAwaitingDeliverPostingNumbers">Postings the marketplace no longer prints labels for.</param>
/// <param name="UnreadablePostingNumbers">Postings whose label arrived but could not be read, so no page
/// can be tied to a posting.</param>
public record LabelBundle(
    byte[]? Pdf,
    IReadOnlyList<string> NotReadyPostingNumbers,
    IReadOnlyList<Guid> NonMarketplaceOrderIds,
    IReadOnlyList<string> NotAwaitingDeliverPostingNumbers,
    IReadOnlyList<string> UnreadablePostingNumbers);

public interface IMarketplaceLabelService
{
    Task FillMissingBarcodesAsync(IEnumerable<MarketplaceOrder> orders, CancellationToken ct);

    /// <summary>
    /// <paramref name="forceRegenerate"/> ignores the stored label and fetches a fresh one from the
    /// marketplace, replacing the cached file. Only a posting awaiting shipment can be reprinted that way,
    /// so a stored label whose posting has moved on fails the job instead of falling back to the cache.
    /// </summary>
    Task<LabelBundle> BuildAsync(IReadOnlyList<Guid> orderIds, OrderLabelsGrouping grouping, Guid? userId,
        bool forceRegenerate, bool printAccountName, bool printArticle, bool smallArticle, int copies, CancellationToken ct);
}
