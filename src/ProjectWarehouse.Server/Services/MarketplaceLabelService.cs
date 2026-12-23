using Microsoft.Extensions.Caching.Memory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Files;
using ProjectWarehouse.Server.Infrastructure.Labels;
using ProjectWarehouse.Server.Infrastructure.Marketplaces;
using ProjectWarehouse.Server.Integrations.Abstractions;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Models.Orders;

namespace ProjectWarehouse.Server.Services;

public class MarketplaceLabelService(
    ApplicationDbContext db,
    IMarketplaceProviderRegistry providers,
    IMarketplaceCredentialProtector protector,
    IFileStorage storage,
    IDataFileFactory dataFiles,
    LabelPdfComposer composer,
    IMemoryCache cache,
    IOptions<MarketplacesOptions> options,
    ILogger<MarketplaceLabelService> logger) : IMarketplaceLabelService
{
    private readonly MarketplacesOptions _options = options.Value;

    private const string UnreadableLabelMessage =
        "The label format has changed: the posting barcode cannot be read off the page, so a label cannot "
        + "be matched to its posting. Printing is held back until the reader is updated.";

    public async Task FillMissingBarcodesAsync(IEnumerable<MarketplaceOrder> orders, CancellationToken ct)
    {
        var parcels = orders.SelectMany(m => m.Parcels.Where(p => p.LabelFileId is not null && (m.MarketplaceAccount.Type switch
        {
            MarketplaceType.Ozon => p.Barcode is null && (p.LabelKind != LabelKind.OzonScanitLabel || m.LabelBarcode is null),
            MarketplaceType.Wildberries => p.Barcode is null || p.Barcode == m.LabelBarcode,
            _ => false,
        }))).ToList();
        if (parcels.Count == 0)
            return;

        var codes = await ReadCachedQrCodesAsync(parcels.Select(p => p.LabelFileId!.Value), ct);
        foreach (var parcel in parcels)
        {
            if (!codes.TryGetValue(parcel.LabelFileId!.Value, out var code) || code == parcel.Barcode)
                continue;

            // A reprint may have replaced the label while the PDF was being decoded.
            var updated = await db.MarketplaceParcels
                .Where(p => p.Id == parcel.Id && p.LabelFileId == parcel.LabelFileId && p.Barcode == parcel.Barcode)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Barcode, code), ct);
            parcel.Barcode = updated == 1 ? code : await db.MarketplaceParcels
                .Where(p => p.Id == parcel.Id && p.LabelFileId == parcel.LabelFileId)
                .Select(p => p.Barcode).SingleOrDefaultAsync(ct);
        }
    }

    private async Task<IReadOnlyDictionary<Guid, string>> ReadCachedQrCodesAsync(IEnumerable<Guid> labelFileIds,
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, string>();
        var missing = new List<Guid>();
        foreach (var id in labelFileIds.Distinct())
        {
            if (!cache.TryGetValue<string?>((nameof(LabelQrReader), id), out var qrCode))
                missing.Add(id);
            else if (qrCode is not null)
                result[id] = qrCode;
        }

        if (missing.Count == 0)
            return result;

        var files = await db.DataFiles.Where(f => missing.Contains(f.Id))
            .Select(f => new { f.Id, f.StorageKey, f.SizeBytes }).ToListAsync(ct);

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (file.SizeBytes > 1_048_576)
                continue;

            try
            {
                await using var stream = await storage.OpenReadAsync(file.StorageKey, ct);
                if (stream is null)
                    continue;

                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, ct);
                var qrCode = LabelQrReader.Read(buffer.ToArray(), logger);
                cache.Set((nameof(LabelQrReader), file.Id), qrCode, TimeSpan.FromMinutes(30));
                if (qrCode is not null)
                    result[file.Id] = qrCode;
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "Could not read QR code from the stored label {FileId}", file.Id);
            }
        }

        return result;
    }

    public async Task<LabelBundle> BuildAsync(IReadOnlyList<Guid> orderIds, OrderLabelsGrouping grouping,
        Guid? userId, bool forceRegenerate, bool printAccountName, bool printArticle, bool smallArticle, int copies,
        CancellationToken ct)
    {
        var orders = await db.Orders
            .Where(o => orderIds.Contains(o.Id))
            .Include(o => o.MarketplaceOrder).ThenInclude(mo => mo!.MarketplaceAccount)
            .Include(o => o.MarketplaceOrder).ThenInclude(mo => mo!.Parcels.OrderBy(p => p.Index))
            .ThenInclude(p => p.Items)
            .Include(o => o.MarketplaceItems).ThenInclude(i => i.CatalogItem)
            .AsSplitQuery()
            .ToDictionaryAsync(o => o.Id, ct);

        var nonMarketplace = orderIds.Where(id => !orders.TryGetValue(id, out var o) || o.MarketplaceOrder is null)
            .ToList();
        if (nonMarketplace.Count > 0)
            return new LabelBundle(null, [], nonMarketplace, [], []);

        // The marketplace only prints labels for awaiting_deliver, so anything else has to already be
        // cached — a stored label reprints at any status, its posting having been packed long ago.
        // A forced regenerate cannot lean on that cache, so the status has to hold for every posting.
        var notAwaitingDeliver = orderIds
            .Select(id => orders[id].MarketplaceOrder!)
            .Where(mo => (forceRegenerate || !IsCached(mo))
                         && mo.Status != MarketplaceOrderStatus.AwaitingDeliver)
            .Select(mo => mo.PostingNumber)
            .ToList();
        if (notAwaitingDeliver.Count > 0)
            return new LabelBundle(null, [], [], notAwaitingDeliver, []);

        var failures = new LabelFailures();
        // by parcel id
        var labels = new Dictionary<Guid, LabelPage>();

        foreach (var group in orders.Values.GroupBy(o => o.MarketplaceOrder!.MarketplaceAccountId))
            await BuildForAccountAsync(group.Key, [.. group], labels, failures, userId, forceRegenerate, ct);

        // an unreadable label outranks a missing one: it is a defect to fix, not a wait to sit out
        if (failures.Unreadable.Count > 0)
            return new LabelBundle(null, [], [], [], failures.Unreadable);

        if (failures.NotReady.Count > 0)
            return new LabelBundle(null, failures.NotReady, [], [], []);

        // an order's parcels print back to back, in place order
        var pages = OrderPages(orderIds, orders, grouping)
            .Select(id => orders[id])
            .SelectMany(o => o.MarketplaceOrder!.Parcels.Select(parcel => (Order: o, Parcel: parcel)));

        var merged = LabelPdfComposer.Merge([
            .. pages.Select(p => composer.Overlay(labels[p.Parcel.Id].Content,
                printArticle ? BuildArticles(p.Order, p.Parcel) : [],
                ResolveKind(labels[p.Parcel.Id], p.Order.MarketplaceOrder!),
                printAccountName ? AccountLabelName(p.Order.MarketplaceOrder!.MarketplaceAccount) : null,
                smallArticle)),
        ], copies);
        return new LabelBundle(merged, [], [], [], []);
    }

    /// <summary>An order counts as printed only once every one of its parcels is.</summary>
    private static bool IsCached(MarketplaceOrder marketplaceOrder) =>
        marketplaceOrder.Parcels.Count > 0 && marketplaceOrder.Parcels.TrueForAll(p => p.LabelFileId is not null);

    /// <summary>
    /// The parcel a posting-wide label belongs to. Ozon prints per posting, and an Ozon posting is always one
    /// parcel; a posting of several parcels needs a provider that prints per parcel.
    /// </summary>
    private static MarketplaceParcel PostingParcel(Order order) =>
        order.MarketplaceOrder!.Parcels is [var parcel]
            ? parcel
            : throw new InvalidOperationException(
                $"Posting {order.MarketplaceOrder.PostingNumber} has {order.MarketplaceOrder.Parcels.Count} parcels; "
                + "a posting-wide label fits exactly one.");

    private sealed class LabelFailures
    {
        public List<string> NotReady { get; } = [];

        /// <summary>Held back because the page could not be verified, not because it is missing.</summary>
        public List<string> Unreadable { get; } = [];
    }

    /// <summary>
    /// Default is the caller's order, so the printed stack matches the list on screen. Grouped by article,
    /// orders with an identical set of articles print back to back — the packer takes one pile of identical
    /// goods and works through it instead of walking the shelves per label. Grouped by account first, each
    /// store's labels form their own stack, grouped by article inside.
    /// </summary>
    private static IReadOnlyList<Guid> OrderPages(IReadOnlyList<Guid> orderIds,
        IReadOnlyDictionary<Guid, Order> orders, OrderLabelsGrouping grouping)
    {
        // OrderBy is stable, so inside a group the caller's order survives
        return grouping switch
        {
            OrderLabelsGrouping.Article =>
                [.. orderIds.OrderBy(id => ArticleKey(orders[id]), StringComparer.Ordinal)],
            OrderLabelsGrouping.AccountArticle =>
            [
                .. orderIds
                    .OrderBy(id => orders[id].MarketplaceOrder!.MarketplaceAccount.Type)
                    .ThenBy(id => orders[id].MarketplaceOrder!.MarketplaceAccount.Name, StringComparer.Ordinal)
                    // same-named accounts must not interleave
                    .ThenBy(id => orders[id].MarketplaceOrder!.MarketplaceAccountId)
                    .ThenBy(id => ArticleKey(orders[id]), StringComparer.Ordinal),
            ],
            _ => orderIds,
        };
    }

    private static string AccountLabelName(MarketplaceAccount account) => account.ShortName ?? account.Name;

    private static string ArticleKey(Order order) =>
        string.Join('\n', BuildArticles(order, null)
            .Select(a => $"{a.Article} {a.Quantity}")
            .OrderBy(s => s, StringComparer.Ordinal));

    private async Task BuildForAccountAsync(Guid accountId, IReadOnlyList<Order> orders,
        Dictionary<Guid, LabelPage> labels, LabelFailures failures, Guid? userId, bool forceRegenerate,
        CancellationToken ct)
    {
        var account = await db.MarketplaceAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct)
            ?? throw new ValidationException("orderIds", ErrorCode.MarketplaceAccountNotFound,
                "The marketplace account of one of the orders no longer exists.");

        var byPostingNumber = orders.ToDictionary(o => o.MarketplaceOrder!.PostingNumber);
        var missing = new List<Order>();

        foreach (var order in orders)
        {
            // already printed once — never regenerate unless asked to, the label is on a box by now
            if (!forceRegenerate && IsCached(order.MarketplaceOrder!))
            {
                foreach (var parcel in order.MarketplaceOrder!.Parcels)
                    labels[parcel.Id] = new LabelPage(await ReadCachedAsync(parcel.LabelFileId!.Value, ct),
                        parcel.LabelKind);
            }
            else
            {
                missing.Add(order);
            }
        }

        if (missing.Count == 0)
            return;

        var provider = providers.Get(account.Type);
        if (!provider.Capabilities.HasFlag(MarketplaceCapabilities.Labels))
            throw new ValidationException("orderIds", ErrorCode.MarketplaceOrdersNotSupported,
                "This marketplace provider cannot produce labels.");

        if (!protector.TryUnprotect(account.ApiKeyProtected, out var apiKey))
            throw new ValidationException("orderIds", ErrorCode.MarketplaceCredentialsUnreadable,
                "The stored API key can no longer be decrypted.");

        var credentials = new MarketplaceCredentials(account.ExternalClientId, apiKey,
            account.ExternalBusinessId, account.ExternalCampaignId, account.YandexMarketModel);

        // Multibox postings go one at a time: Ozon does not document whether such a posting prints as
        // one page or one per box, and an unexpected page count would shift a whole batch — putting one
        // order's articles onto another order's box.
        foreach (var order in missing.Where(o => o.MarketplaceOrder!.MultiBoxQty > 1))
            await FetchChunkAsync(provider, credentials, [order.MarketplaceOrder!.PostingNumber],
                byPostingNumber, labels, failures, userId, allowSplit: false, ct);

        var single = missing.Where(o => o.MarketplaceOrder!.MultiBoxQty <= 1)
            .Select(o => o.MarketplaceOrder!.PostingNumber)
            .ToList();

        var batchSize = account.Type switch
        {
            MarketplaceType.Wildberries => _options.Wildberries.LabelBatchSize,
            MarketplaceType.YandexMarket => _options.YandexMarket.LabelBatchSize,
            _ => _options.Ozon.LabelBatchSize,
        };
        foreach (var chunk in single.Chunk(Math.Max(1, batchSize)))
            await FetchChunkAsync(provider, credentials, chunk, byPostingNumber, labels, failures,
                userId, allowSplit: true, ct);
    }

    /// <summary>
    /// Fetches one chunk. <c>allowSplit</c> is true for batches, where one page is expected per posting;
    /// false for a single-posting request, where the whole response — however many pages — is its label.
    /// </summary>
    private async Task FetchChunkAsync(IMarketplaceProvider provider, MarketplaceCredentials credentials,
        IReadOnlyList<string> chunk, IReadOnlyDictionary<string, Order> byPostingNumber,
        Dictionary<Guid, LabelPage> labels, LabelFailures failures, Guid? userId, bool allowSplit,
        CancellationToken ct)
    {
        ExternalLabelDocument document;
        try
        {
            document = await provider.FetchLabelDocumentAsync(credentials, chunk, ct);
        }
        // Rejected credentials fail every posting alike — marking them not ready would bury the real cause
        catch (MarketplaceApiException ex) when (!ex.IsCredentialsRejected)
        {
            if (allowSplit && chunk.Count > 1)
            {
                logger.LogWarning(ex, "Label request for {PostingCount} posting(s) failed with status {Status}; splitting",
                    chunk.Count, ex.StatusCode);
                await RetrySplitAsync(provider, credentials, chunk, byPostingNumber, labels,
                    failures, userId, ct);
                return;
            }

            logger.LogError(ex, "Label request for {PostingNumbers} failed with status {Status}",
                string.Join(", ", chunk), ex.StatusCode);
            await MarkNotReadyAsync([.. chunk.Select(p => new ExternalLabelFailure(p, ex.Message))],
                byPostingNumber, failures, ct);
            return;
        }

        if (document is { IsReady: true, Pages: { } postingPages })
        {
            await StorePagesAsync(chunk, postingPages, document.Unreadable, byPostingNumber, labels, failures,
                userId, ct);
            return;
        }

        if (!document.IsReady || document.Content is null || document.Content.Length == 0)
        {
            // A verdict on the whole batch with no per-posting detail — the marketplace never started the
            // job, or did not finish it in time. Splitting is the only way to tell a stuck posting apart.
            if (allowSplit && chunk.Count > 1)
                await RetrySplitAsync(provider, credentials, chunk, byPostingNumber, labels,
                    failures, userId, ct);
            else
                await MarkNotReadyAsync(chunk, byPostingNumber, failures, ct);
            return;
        }

        // A named failure is per-posting: the rest of the batch printed and its pages are in hand.
        // Only this chunk's postings count — byPostingNumber spans the whole account.
        var requested = chunk.ToHashSet(StringComparer.Ordinal);
        var unprinted = document.Unprinted
            .Where(u => requested.Contains(u.PostingNumber))
            .ToList();
        if (unprinted.Count > 0)
            await MarkNotReadyAsync(unprinted, byPostingNumber, failures, ct);

        var refused = unprinted.Select(u => u.PostingNumber).ToHashSet(StringComparer.Ordinal);
        var printed = chunk.Where(p => !refused.Contains(p)).ToList();
        if (printed.Count == 0)
            return;

        IReadOnlyList<LabelPage> perPosting;
        if (allowSplit && printed.Count > 1)
        {
            var pageCount = LabelPdfComposer.PageCount(document.Content);
            if (pageCount != printed.Count)
            {
                // Page count is the cheap check. If it does not hold, retrying in smaller chunks costs HTTP
                // calls; guessing costs mislabelled boxes.
                logger.LogWarning(
                    "Ozon returned {PageCount} label page(s) for {PostingCount} printed posting(s); refetching in smaller chunks",
                    pageCount, printed.Count);
                await RetrySplitAsync(provider, credentials, printed, byPostingNumber, labels,
                    failures, userId, ct);
                return;
            }

            var pages = LabelPdfComposer.SplitPages(document.Content);
            switch (MatchPages(printed, byPostingNumber, pages, out var matched))
            {
                case LabelMatch.Matched:
                    perPosting = matched;
                    break;

                case LabelMatch.Unreadable:
                    logger.LogError(
                        "No label page out of {PageCount} could be read; the marketplace has changed the label format",
                        pages.Count);
                    await MarkUnreadableAsync(printed, byPostingNumber, failures, ct);
                    return;

                default:
                    await RetrySplitAsync(provider, credentials, printed, byPostingNumber, labels,
                        failures, userId, ct);
                    return;
            }
        }
        else
        {
            // one posting, so the whole response is its label; the text only decides where the articles go
            var marketplaceOrder = byPostingNumber[printed[0]].MarketplaceOrder!;
            var kind = Identify(LabelTextReader.ReadText(document.Content), marketplaceOrder);
            perPosting = [new LabelPage(document.Content, kind)];
        }

        for (var i = 0; i < printed.Count; i++)
        {
            var order = byPostingNumber[printed[i]];
            var page = perPosting[i];
            var parcel = PostingParcel(order);
            var barcode = page.Kind == LabelKind.OzonScanitLabel && order.MarketplaceOrder!.LabelBarcode is not null
                ? null
                : LabelQrReader.Read(page.Content, logger);
            await StoreAsync(order, parcel, page, document.ContentType ?? "application/pdf", labels, userId, ct, barcode);
        }
    }

    /// <summary>
    /// Pages the marketplace already tied to their postings. A posting of the chunk without one is not printed —
    /// Wildberries silently leaves out a task it will not print — and there is no batch verdict to split on.
    /// A posting in <paramref name="unreadable"/> came back with a page the provider could not read.
    /// </summary>
    private async Task StorePagesAsync(IReadOnlyList<string> chunk, IReadOnlyList<ExternalLabelPage> pages,
        IReadOnlyList<ExternalLabelFailure> unreadable, IReadOnlyDictionary<string, Order> byPostingNumber,
        Dictionary<Guid, LabelPage> labels, LabelFailures failures, Guid? userId, CancellationToken ct)
    {
        var byPosting = pages
            .GroupBy(p => p.PostingNumber, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var broken = unreadable
            .Where(u => chunk.Contains(u.PostingNumber, StringComparer.Ordinal))
            .DistinctBy(u => u.PostingNumber, StringComparer.Ordinal)
            .ToList();
        if (broken.Count > 0)
            await MarkAsync(broken, ErrorCode.MarketplaceLabelFormatChanged, byPostingNumber, failures, ct);

        var missing = chunk
            .Where(p => !byPosting.ContainsKey(p) && broken.All(u => u.PostingNumber != p))
            .ToList();
        if (missing.Count > 0)
            await MarkNotReadyAsync(missing, byPostingNumber, failures, ct);

        foreach (var postingNumber in chunk.Where(p => byPosting.ContainsKey(p) && broken.All(u => u.PostingNumber != p)))
        {
            var order = byPostingNumber[postingNumber];
            var marketplaceOrder = order.MarketplaceOrder!;
            var postingPages = byPosting[postingNumber];
            var mapped = marketplaceOrder.Parcels.Select(parcel => (Parcel: parcel,
                Pages: postingPages.Where(p => p.ParcelExternalId is null
                    ? marketplaceOrder.Parcels.Count == 1 : p.ParcelExternalId == parcel.ExternalId).ToArray())).ToArray();
            if (mapped.Any(m => m.Pages.Length != 1) || postingPages.Count != mapped.Length)
            {
                await MarkNotReadyAsync([postingNumber], byPostingNumber, failures, ct);
                continue;
            }
            foreach (var (parcel, matches) in mapped)
            {
                var page = matches[0];
                var barcode = page.Kind == LabelKind.WildberriesSticker ? page.Barcode : page.Barcode ?? parcel.Barcode;
                await StoreAsync(order, parcel, new LabelPage(page.Content, page.Kind), "application/pdf", labels, userId,
                    ct, barcode, page.LabelNumber);
            }
        }
    }

    /// <summary>A null <see cref="Kind"/> is an unidentified format, resolved again on every print.</summary>
    private sealed record LabelPage(byte[] Content, LabelKind? Kind);

    /// <summary>
    /// The layout for an unidentified label is guessed per print and never stored, so a fix to
    /// <see cref="Identify"/> applies to labels already in the cache.
    /// </summary>
    private LabelKind ResolveKind(LabelPage page, MarketplaceOrder marketplaceOrder)
    {
        if (page.Kind is { } kind)
            return kind;

        if (Identify(LabelTextReader.ReadText(page.Content), marketplaceOrder) is { } identified)
            return identified;

        logger.LogWarning(
            "Label for {PostingNumber} carries neither its scanit nor its posting number; stamping with the {Kind} layout",
            marketplaceOrder.PostingNumber, LabelKind.OzonScanitLabel);
        return LabelKind.OzonScanitLabel;
    }

    /// <summary>
    /// Lays the pages out in <paramref name="chunk"/> order using what each page prints to identify its
    /// posting, so the mapping does not rest on the marketplace returning pages in the order they were
    /// asked for.
    /// </summary>
    /// <remarks>
    /// Every posting has to find exactly one page by its scanit or its posting number. A posting found on
    /// no page, or on a page another posting already claimed, fails the whole chunk: one wrong page means
    /// one wrong box, and refetching in smaller chunks is the cheap way out.
    /// </remarks>
    private LabelMatch MatchPages(IReadOnlyList<string> chunk,
        IReadOnlyDictionary<string, Order> byPostingNumber, IReadOnlyList<byte[]> pages,
        out IReadOnlyList<LabelPage> matched)
    {
        matched = [];

        var pageTexts = pages.Select(LabelTextReader.ReadText).ToList();

        // Not one page gave up its text. That is the reader failing to understand the file rather than a
        // page landing on the wrong posting, and refetching in smaller chunks would only hide it behind a
        // hundred extra calls. Refusing to print is what makes a format change visible on the first batch.
        if (pageTexts.TrueForAll(t => string.IsNullOrWhiteSpace(t)))
            return LabelMatch.Unreadable;

        var result = new LabelPage[chunk.Count];
        var taken = new bool[pages.Count];

        for (var i = 0; i < chunk.Count; i++)
        {
            var marketplaceOrder = byPostingNumber[chunk[i]].MarketplaceOrder!;
            var hits = Enumerable.Range(0, pages.Count)
                .Select(p => (Page: p, Kind: taken[p] ? null : Identify(pageTexts[p], marketplaceOrder)))
                .Where(h => h.Kind is not null)
                .ToList();

            if (hits.Count != 1)
            {
                logger.LogWarning(
                    "Label page for {PostingNumber} matched {HitCount} page(s); refetching in smaller chunks",
                    chunk[i], hits.Count);
                return LabelMatch.Mismatch;
            }

            result[i] = new LabelPage(pages[hits[0].Page], hits[0].Kind!.Value);
            taken[hits[0].Page] = true;
        }

        matched = result;
        return LabelMatch.Matched;
    }

    /// <summary>
    /// Which label format <paramref name="text"/> is, provided it belongs to the posting at all. Ozon prints
    /// the scanit on its beta labels, and the posting number where the beta is off or the posting holds more
    /// than one unit. Only Ozon labels are read: another marketplace's page arrives with its kind already set.
    /// </summary>
    private static LabelKind? Identify(string? text, MarketplaceOrder marketplaceOrder)
    {
        if (marketplaceOrder.MarketplaceAccount.Type != MarketplaceType.Ozon)
            return null;

        if (LabelTextReader.ContainsBarcode(text, marketplaceOrder.LabelBarcode))
            return LabelKind.OzonScanitLabel;

        if (LabelTextReader.ContainsBarcode(text, marketplaceOrder.PostingNumber))
            return LabelKind.OzonPostingLabel;

        return null;
    }

    private enum LabelMatch
    {
        Matched,

        /// <summary>A page was read but claimed by no posting, or by more than one.</summary>
        Mismatch,

        /// <summary>No page yielded any text at all — the reader does not understand the file.</summary>
        Unreadable,
    }

    private async Task RetrySplitAsync(IMarketplaceProvider provider, MarketplaceCredentials credentials,
        IReadOnlyList<string> chunk, IReadOnlyDictionary<string, Order> byPostingNumber,
        Dictionary<Guid, LabelPage> labels, LabelFailures failures, Guid? userId, CancellationToken ct)
    {
        // Halving pays off when one or two postings sink the batch: a handful of requests instead of one
        // per posting. When the whole batch is stuck every half fails too and it still ends one at a time,
        // with the halving requests on top — an accepted cost.
        if (chunk.Count > Math.Max(1, _options.Ozon.LabelSplitThreshold))
        {
            var half = (chunk.Count + 1) / 2;
            await FetchChunkAsync(provider, credentials, [.. chunk.Take(half)], byPostingNumber, labels,
                failures, userId, allowSplit: true, ct);
            await FetchChunkAsync(provider, credentials, [.. chunk.Skip(half)], byPostingNumber, labels,
                failures, userId, allowSplit: true, ct);
            return;
        }

        foreach (var postingNumber in chunk)
            await FetchChunkAsync(provider, credentials, [postingNumber], byPostingNumber, labels,
                failures, userId, allowSplit: false, ct);
    }

    private Task MarkNotReadyAsync(IReadOnlyList<string> postingNumbers,
        IReadOnlyDictionary<string, Order> byPostingNumber, LabelFailures failures, CancellationToken ct) =>
        MarkAsync([.. postingNumbers.Select(p => new ExternalLabelFailure(p, null))],
            ErrorCode.MarketplaceLabelNotReady, byPostingNumber, failures, ct);

    private Task MarkNotReadyAsync(IReadOnlyList<ExternalLabelFailure> unprinted,
        IReadOnlyDictionary<string, Order> byPostingNumber, LabelFailures failures, CancellationToken ct) =>
        MarkAsync(unprinted, ErrorCode.MarketplaceLabelNotReady, byPostingNumber, failures, ct);

    private Task MarkUnreadableAsync(IReadOnlyList<string> postingNumbers,
        IReadOnlyDictionary<string, Order> byPostingNumber, LabelFailures failures, CancellationToken ct) =>
        MarkAsync([.. postingNumbers.Select(p => new ExternalLabelFailure(p, UnreadableLabelMessage))],
            ErrorCode.MarketplaceLabelFormatChanged, byPostingNumber, failures, ct);

    /// <summary>
    /// Records why a label is missing. The marketplace's own wording, when it gave one, goes into
    /// <see cref="MarketplaceParcel.LabelError"/> — it is the only clue the packer gets about a posting
    /// the marketplace refuses to print.
    /// </summary>
    private async Task MarkAsync(IReadOnlyList<ExternalLabelFailure> reasons, ErrorCode code,
        IReadOnlyDictionary<string, Order> byPostingNumber, LabelFailures failures, CancellationToken ct)
    {
        var bucket = code == ErrorCode.MarketplaceLabelFormatChanged ? failures.Unreadable : failures.NotReady;

        foreach (var reason in reasons)
        {
            bucket.Add(reason.PostingNumber);
            foreach (var parcel in byPostingNumber[reason.PostingNumber].MarketplaceOrder!.Parcels)
                parcel.LabelError = AppProblems.MakeError(code, string.IsNullOrWhiteSpace(reason.Message)
                    ? "The marketplace has not produced this label yet." : reason.Message);
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task StoreAsync(Order order, MarketplaceParcel parcel, LabelPage page, string contentType,
        Dictionary<Guid, LabelPage> labels, Guid? userId, CancellationToken ct, string? barcode, string? labelNumber = null)
    {
        // The DataFile row commits before LabelFileId is set. A crash in between leaves an orphan that
        // the file GC reclaims after OrphanTtlHours — self-healing, so no transaction is needed. The
        // same GC picks up the file a regenerate replaces.
        using var content = new MemoryStream(page.Content);
        var file = await dataFiles.CreateAsync(content, contentType,
            $"label-{order.MarketplaceOrder!.PostingNumber}.pdf", page.Content.Length, userId, ct: ct);

        parcel.LabelFileId = file.Id;
        parcel.LabelKind = page.Kind;
        parcel.LabelFetchedAt = DateTime.UtcNow;
        parcel.LabelError = null;
        parcel.Barcode = barcode;
        if (labelNumber is not null)
            order.MarketplaceOrder!.LabelBarcode = labelNumber;
        await db.SaveChangesAsync(ct);

        labels[parcel.Id] = page;
    }

    /// <summary>
    /// The articles from the order's snapshot, so the label names what the boxes hold: a remapped card
    /// reaches the label only once the order itself is rebound. A parcel that states its contents prints
    /// those; one that does not — or no parcel at all — prints the whole order. A part of a unit prints as one.
    /// </summary>
    private static IReadOnlyList<LabelArticle> BuildArticles(Order order, MarketplaceParcel? parcel)
    {
        if (parcel is not { Items.Count: > 0 })
            return
            [
                .. order.MarketplaceItems
                    .Where(i => i.CatalogItem is not null)
                    .Select(i => new LabelArticle(i.CatalogItem!.EffectiveLabelText, i.Quantity)),
            ];

        var contents = parcel.Items.ToDictionary(i => i.OrderMarketplaceItemId, i => i.Quantity ?? 1);
        return
        [
            .. order.MarketplaceItems
                .Where(i => i.CatalogItem is not null && contents.ContainsKey(i.Id))
                .Select(i => new LabelArticle(i.CatalogItem!.EffectiveLabelText, contents[i.Id])),
        ];
    }

    private async Task<byte[]> ReadCachedAsync(Guid fileId, CancellationToken ct)
    {
        var storageKey = await db.DataFiles.Where(f => f.Id == fileId).Select(f => f.StorageKey)
            .FirstAsync(ct);

        await using var stream = await storage.OpenReadAsync(storageKey, ct)
            ?? throw new ValidationException("orderIds", ErrorCode.DataFileNotFound,
                "A cached label file is missing from storage.");

        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }
}
