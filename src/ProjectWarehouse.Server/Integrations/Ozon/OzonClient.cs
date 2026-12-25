using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Neisvestney.Marketplaces.Ozon;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure.Marketplaces;
using ProjectWarehouse.Server.Integrations.Abstractions;

namespace ProjectWarehouse.Server.Integrations.Ozon;

public class OzonClient(
    IOzonApiClient api,
    IHttpClientFactory httpClients,
    IOptions<MarketplacesOptions> options,
    ILogger<OzonClient> logger) : IOzonClient
{
    /// <summary>Carries no Ozon credentials: the label file is served from a public CDN, not the API.</summary>
    public const string LabelDownloadClientName = "ozon-label-download";

    /// <summary>The only label task type seen so far; see <see cref="GetPackageLabelAsync"/>.</summary>
    private const string SmallLabel = "small_label";

    // spec caps: /v2/warehouse/list rejects limit > 200; /v3/product/list allows up to 1000
    private const int WarehousePageSize = 200;
    private const int CardPageSize = 200;
    private const int PostingPageSize = 100;
    private const int ReturnPageSize = 500;

    /// <summary>Spec cap on <c>filter.order_numbers</c> of /v4/posting/fbs/list.</summary>
    private const int OrderNumberBatchSize = 100;

    /// <summary>
    /// Postings asked about by number in one call to /v3/posting/fbo/list. The spec allows 1000; a batch
    /// the size of a page keeps one call to one page.
    /// </summary>
    private const int PostingNumberBatchSize = PostingPageSize;

    /// <summary>The only posting state WMS assembles — see the FBS section of the marketplaces spec.</summary>
    private const string AwaitingDeliver = "awaiting_deliver";

    /// <summary>Handed to the seller but not packed yet — imported as a draft, never assembled.</summary>
    private const string AwaitingPackaging = "awaiting_packaging";

    /// <summary>Ozon's accounting days are Moscow days; a later day is not asked for.</summary>
    private const string MoscowZoneId = "Europe/Moscow";

    /// <summary>Spec cap on the period of /v1/finance/products/buyout.</summary>
    private const int BuyoutWindowDays = 31;

    /// <summary>Path of the buyout report, which the resilience handler never retries on a 429.</summary>
    public const string BuyoutReportPath = "/v1/finance/products/buyout";

    /// <summary>Return states in which the item never went back: cancelled by the buyer or rejected.</summary>
    private static readonly HashSet<string> CancelledReturnStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cancelled", "Rejected", "CrmRejected", "CancelledDisputeNotOpen",
    };

    private readonly OzonOptions _options = options.Value.Ozon;

    public async Task PingAsync(CancellationToken ct) =>
        await api.WarehouseListV2Async(new V2WarehouseListV2Request { Limit = 1 }, ct);

    public async Task<IReadOnlyList<ExternalWarehouse>> GetWarehousesAsync(CancellationToken ct)
    {
        var result = new List<ExternalWarehouse>();
        string? cursor = null;

        do
        {
            var response = await api.WarehouseListV2Async(
                new V2WarehouseListV2Request { Limit = WarehousePageSize, Cursor = cursor }, ct);

            foreach (var warehouse in response.Warehouses ?? [])
            {
                if (warehouse.Warehouse_id is not { } externalId)
                    continue;

                result.Add(new ExternalWarehouse(
                    externalId.ToString(CultureInfo.InvariantCulture),
                    warehouse.Name ?? externalId.ToString(CultureInfo.InvariantCulture),
                    ToKind(warehouse),
                    ToStatus(warehouse.Status),
                    warehouse.Status,
                    warehouse.Address_info?.Address));
            }

            cursor = response.Has_next == true ? response.Cursor : null;
            if (cursor is not null)
                await DelayBetweenPagesAsync(ct);
        } while (!string.IsNullOrEmpty(cursor));

        return result;
    }

    public async IAsyncEnumerable<IReadOnlyList<ExternalCard>> GetCardsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        string? lastId = null;

        while (true)
        {
            var listResponse = await api.ProductAPI_GetProductListAsync(
                new Productv3GetProductListRequest { Limit = CardPageSize, Last_id = lastId, Filter = new Productv3GetProductListRequestFilter()}, ct);

            var productIds = (listResponse.Result?.Items ?? [])
                .Select(i => i.Product_id)
                .OfType<long>()
                .Select(id => id.ToString(CultureInfo.InvariantCulture))
                .ToList();

            if (productIds.Count == 0)
                yield break;

            // /v3/product/list returns identifiers only — the card itself needs a second call
            var infoResponse = await api.ProductAPI_GetProductInfoListAsync(
                new V3GetProductInfoListRequest { Product_id = productIds }, ct);

            var cards = (infoResponse.Items ?? [])
                .Select(ToExternalCard)
                .OfType<ExternalCard>()
                .ToList();

            if (cards.Count > 0)
                yield return cards;

            lastId = listResponse.Result?.Last_id;
            if (string.IsNullOrEmpty(lastId) || productIds.Count < CardPageSize)
                yield break;

            await DelayBetweenPagesAsync(ct);
        }
    }

    public async Task<ExternalSellerInfo> GetSellerInfoAsync(CancellationToken ct)
    {
        var company = (await api.SellerAPI_SellerInfoAsync(ct)).Company;

        return new ExternalSellerInfo(
            Trim(company?.Name),
            Trim(company?.Legal_name),
            Trim(company?.Inn),
            Trim(company?.Ogrn),
            Trim(company?.Ownership_form));
    }

    public async IAsyncEnumerable<IReadOnlyList<ExternalPosting>> GetActivePostingsAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        string? cursor = null;

        // Ozon demands a cutoff (or delivering_date) window and answers 400 without one, even though its
        // spec marks no filter field as required. Cutoff is the assembly deadline, so the window is kept
        // wide on purpose — see OzonOptions.CutoffWindowPastDays.
        var now = DateTimeOffset.UtcNow;
        var cutoffFrom = now.AddDays(-_options.CutoffWindowPastDays);
        var cutoffTo = now.AddDays(_options.CutoffWindowFutureDays);

        do
        {
            var response = await api.PostingFbsUnfulfilledListAsync(
                new PostingFbsUnfulfilledListRequest
                {
                    Limit = PostingPageSize,
                    Cursor = cursor,
                    // oldest first, so pages stay stable while new postings keep arriving
                    Sort_dir = PostingFbsUnfulfilledListRequestSortDirEnum.ASC,
                    Filter = new PostingFbsUnfulfilledListRequestFilter
                    {
                        Statuses = [AwaitingPackaging, AwaitingDeliver],
                        Cutoff_from = cutoffFrom,
                        Cutoff_to = cutoffTo,
                    },
                    // rides along on a call already being made — no extra request, no extra rate limit
                    With = new PostingFbsUnfulfilledListRequestWith { Financial_data = true, Analytics_data = true },
                }, ct);

            var postings = (response.Postings ?? [])
                .Select(ToExternalPosting)
                .OfType<ExternalPosting>()
                .ToList();

            if (postings.Count > 0)
                yield return postings;

            cursor = response.Has_next == true ? response.Cursor : null;
            if (!string.IsNullOrEmpty(cursor))
                await DelayBetweenPagesAsync(ct);
        } while (!string.IsNullOrEmpty(cursor));
    }

    public async IAsyncEnumerable<IReadOnlyList<ExternalPosting>> GetPostingsAsync(
        ExternalPostingQuery query, [EnumeratorCancellation] CancellationToken ct)
    {
        if (query is { Scheme: ExternalPostingScheme.Fbo, StatusChangedSince: not null })
            throw new ArgumentException("FBO postings cannot be filtered by status change date.", nameof(query));

        var statuses = ToRawStatuses(query.Scheme, query.Statuses);
        // the change range spans the whole query, not the creation slice being read
        (DateTimeOffset From, DateTimeOffset To)? statusChanged = query.StatusChangedSince is { } changed
            ? (new DateTimeOffset(DateTime.SpecifyKind(changed, DateTimeKind.Utc)),
                new DateTimeOffset(DateTime.SpecifyKind(query.To, DateTimeKind.Utc)))
            : null;
        var firstCall = true;

        foreach (var (since, to) in PeriodWindows(query.Since, query.To))
        {
            string? cursor = null;

            do
            {
                if (!firstCall)
                    await DelayBetweenPagesAsync(ct);
                firstCall = false;

                var page = await FetchPostingPageAsync(query.Scheme, since, to, statuses, null, cursor, ct,
                    statusChanged: statusChanged);

                if (page.Postings.Count > 0)
                    yield return page.Postings;

                cursor = page.Cursor;
            } while (!string.IsNullOrEmpty(cursor));
        }
    }

    public async IAsyncEnumerable<IReadOnlyList<ExternalReturn>> GetReturnsAsync(
        ExternalReturnQuery query, [EnumeratorCancellation] CancellationToken ct)
    {
        // unlike postings, the period is not capped, so a multi-year history is asked for in one go
        var filter = ToReturnsFilter(query);
        long? lastId = null;

        while (true)
        {
            var response = await api.ReturnsListAsync(
                new V1GetReturnsListRequest { Limit = ReturnPageSize, Last_id = lastId, Filter = filter }, ct);

            var items = response.Returns ?? [];
            var returns = items.Select(ToExternalReturn).OfType<ExternalReturn>().ToList();

            if (returns.Count > 0)
                yield return returns;

            lastId = items.LastOrDefault()?.Id;
            if (response.Has_next != true || lastId is null)
                yield break;

            await DelayBetweenPagesAsync(ct);
        }
    }

    public async IAsyncEnumerable<IReadOnlyList<ExternalAccrual>> GetAccrualsAsync(
        DateOnly from, DateOnly to, [EnumeratorCancellation] CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, MoscowZoneId));
        var last = to > today ? today : to;
        var firstCall = true;

        for (var day = from; day <= last; day = day.AddDays(1))
        {
            var date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            // the cursor lives 15 minutes and is only valid for the day it was issued with
            var lastId = "";
            var seenCursors = new HashSet<string>();

            do
            {
                if (!firstCall)
                    await Task.Delay(_options.AccrualRequestDelayMs, ct);
                firstCall = false;

                var response = await api.GetFinanceAccrualByDayAsync(
                    new GetFinanceAccrualByDayRequest { Date = date, Last_id = lastId }, ct);

                var items = response.Accruals ?? [];
                var accruals = items.Select(ToExternalAccrual).OfType<ExternalAccrual>().ToList();

                if (accruals.Count > 0)
                    yield return accruals;

                lastId = items.Count > 0 ? response.Last_id ?? "" : "";
                // the beta method has no has_next flag; a cursor handed out twice would page forever
                if (lastId.Length > 0 && !seenCursors.Add(lastId))
                {
                    logger.LogWarning("Ozon accruals of {Date} repeated cursor {Cursor}, the rest of the day is skipped",
                        date, lastId);
                    break;
                }
            } while (lastId.Length > 0);
        }
    }

    public async IAsyncEnumerable<ExternalBuyoutWindow> GetBuyoutsAsync(
        DateOnly from, DateOnly to, bool followsBuyoutCall, bool oldestFirst,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, MoscowZoneId));
        var last = to > today ? today : to;

        // cut from the end read first, so only the last window may come out short
        var windows = new List<(DateOnly Start, DateOnly End)>();
        if (oldestFirst)
            for (var start = from; start <= last; start = start.AddDays(BuyoutWindowDays))
            {
                var end = start.AddDays(BuyoutWindowDays - 1);
                windows.Add((start, end > last ? last : end));
            }
        else
            for (var end = last; end >= from; end = end.AddDays(-BuyoutWindowDays))
            {
                var start = end.AddDays(-(BuyoutWindowDays - 1));
                windows.Add((start < from ? from : start, end));
            }

        var first = true;
        foreach (var (start, end) in windows)
        {
            // otherwise the first window follows the accrual journal's last call, which shares the finance rate limit
            await Task.Delay(first && !followsBuyoutCall
                ? _options.BuyoutAfterAccrualDelayMs
                : _options.BuyoutRequestDelayMs, ct);
            first = false;

            var response = await api.GetFinanceProductsBuyoutAsync(new V1GetFinanceProductsBuyoutRequest
            {
                Date_from = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Date_to = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            }, ct);

            var accruals = new List<ExternalAccrual>();
            foreach (var posting in (response.Products ?? []).GroupBy(p => Trim(p.Posting_number)))
            {
                if (posting.Key is not { } number)
                {
                    logger.LogWarning("Ozon buyout rows without a posting number skipped: {Count}", posting.Count());
                    continue;
                }

                // the report names no currency; Ozon settles with its sellers in roubles
                var lines = InStableOrder(posting
                    .Where(p => p.Amount is not null)
                    .Select(p => new ExternalAccrualLine(MarketplaceAccrualCategory.Sale, null, ToSku(p.Sku),
                        Math.Round(p.Amount!.Value, 2), "RUB")));

                // nothing to store would read as a new accrual on every run
                if (lines.Count == 0)
                {
                    logger.LogWarning("Ozon buyout of posting {PostingNumber} has no amounts, skipped", number);
                    continue;
                }

                accruals.Add(new ExternalAccrual($"buyout:{number}", end, MarketplaceAccrualScope.Posting, number,
                    lines, MarketplaceAccrualSource.BuyoutReport));
            }

            yield return new ExternalBuyoutWindow(start, end, accruals);
        }
    }

    internal ExternalAccrual? ToExternalAccrual(GetFinanceAccrualByDayResponseAccrual accrual)
    {
        if (accrual.Accrual_id is not { } id
            || !DateOnly.TryParseExact(accrual.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
        {
            logger.LogWarning("Ozon accrual without an id or a date skipped: {AccrualId} {Date}",
                accrual.Accrual_id, accrual.Date);
            return null;
        }

        var lines = new List<ExternalAccrualLine>();
        var bonuses = new List<(int SaleIndex, decimal Amount)>();
        var currency = Trim(accrual.Total_amount?.Currency);
        MarketplaceAccrualScope scope;

        if (accrual.Posting is { } posting)
        {
            scope = MarketplaceAccrualScope.Posting;
            foreach (var product in posting.Products ?? [])
            {
                var sku = ToSku(product.Sku);

                // the sale is not an accrued amount of its own but rides on the commission block;
                // seller_price is per unit, sale_amount is the whole line
                if (product.Commission is { } commission)
                {
                    var saleIndex = lines.Count;
                    AddLine(lines, MarketplaceAccrualCategory.Sale, OzonAccrualTypes.SaleCommission, sku,
                        commission.Sale_amount?.Amount, commission.Sale_amount?.Currency);
                    if (lines.Count > saleIndex && commission.Bonus is { } bonus
                        && ParseMoney(bonus.Amount) is { } amount && amount != 0
                        && Trim(bonus.Currency) == currency)
                        bonuses.Add((saleIndex, amount));
                    AddLine(lines, MarketplaceAccrualCategory.Commission, OzonAccrualTypes.SaleCommission, sku,
                        commission.Commission?.Amount, commission.Commission?.Currency);
                }

                foreach (var service in product.Delivery?.Services ?? [])
                    AddTyped(lines, service.Type_id, sku, service.Accrued?.Amount, service.Accrued?.Currency);
            }
        }
        else if (accrual.Item_fees is { } itemFees)
        {
            scope = MarketplaceAccrualScope.Item;
            foreach (var item in itemFees.Fees ?? [])
            foreach (var fee in item.Fees ?? [])
                AddTyped(lines, fee.Type_id, ToSku(item.Sku), fee.Accrued?.Amount, fee.Accrued?.Currency);
        }
        else if (accrual.Non_item_fee is { } nonItemFee)
        {
            scope = MarketplaceAccrualScope.Account;
            AddTyped(lines, nonItemFee.Type_id, null, nonItemFee.Accrued?.Amount, nonItemFee.Accrued?.Currency);
        }
        else if (accrual.Container_fees is { } containerFees)
        {
            scope = MarketplaceAccrualScope.Container;
            foreach (var fee in containerFees.Fees ?? [])
                AddTyped(lines, fee.Type_id, null, fee.Accrued?.Amount, fee.Accrued?.Currency);
        }
        else
        {
            logger.LogWarning("Ozon accrual {AccrualId} of category {Category} carries no known block",
                id, accrual.Accrued_category);
            scope = MarketplaceAccrualScope.Unknown;
        }

        if (ParseMoney(accrual.Total_amount?.Amount) is { } expected)
        {
            var sum = lines.Sum(l => l.Amount);
            // Some Ozon sales already include the bonus in sale_amount.
            if (sum != expected && currency != null && lines.All(l => l.CurrencyCode == currency)
                && sum + bonuses.Sum(b => b.Amount) == expected)
            {
                foreach (var (index, amount) in bonuses)
                    lines[index] = lines[index] with { Amount = lines[index].Amount + amount };
            }
            else if (sum != expected)
                logger.LogWarning("Ozon accrual {AccrualId} rows sum to {Sum}, its total is {Total}",
                    id, sum, expected);
        }

        return new ExternalAccrual(id.ToString(CultureInfo.InvariantCulture), date, scope,
            Trim(accrual.Unit_number), InStableOrder(lines));
    }

    // Ozon lists an accrual's lines in no stable order; a fixed one keeps each line on its stored LineNo
    private static List<ExternalAccrualLine> InStableOrder(IEnumerable<ExternalAccrualLine> lines) => lines
        .OrderBy(l => l.RawTypeId, StringComparer.Ordinal)
        .ThenBy(l => l.Sku, StringComparer.Ordinal)
        .ThenBy(l => l.Category)
        .ThenBy(l => l.CurrencyCode, StringComparer.Ordinal)
        .ThenBy(l => l.Amount)
        .ToList();

    private void AddTyped(List<ExternalAccrualLine> lines, int? typeId, string? sku, string? amount,
        string? currency)
    {
        if (typeId is not { } type)
        {
            logger.LogWarning("Ozon accrual line without a type_id skipped");
            return;
        }

        var category = OzonAccrualTypes.CategoryOf(type);
        if (category == MarketplaceAccrualCategory.Unknown)
            logger.LogWarning("Ozon accrual type {TypeId} has no category mapping", type);

        AddLine(lines, category, type, sku, amount, currency);
    }

    private static void AddLine(List<ExternalAccrualLine> lines, MarketplaceAccrualCategory category, int typeId,
        string? sku, string? amount, string? currency)
    {
        if (ParseMoney(amount) is { } value)
            lines.Add(new ExternalAccrualLine(category, typeId.ToString(CultureInfo.InvariantCulture), sku, value,
                Trim(currency)));
    }

    private static decimal? ParseMoney(string? amount) =>
        decimal.TryParse(amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static string? ToSku(long? sku) => sku?.ToString(CultureInfo.InvariantCulture);

    /// <summary>Exactly one date filter or none — Ozon rejects a request carrying two.</summary>
    private static GetReturnsListRequestFilter ToReturnsFilter(ExternalReturnQuery query)
    {
        var filter = new GetReturnsListRequestFilter
        {
            Compensation_status_id = (int?)query.CompensationStatus,
        };

        if (query is not { Since: { } since, To: { } to })
            return filter;

        var from = new DateTimeOffset(DateTime.SpecifyKind(since, DateTimeKind.Utc));
        var till = new DateTimeOffset(DateTime.SpecifyKind(to, DateTimeKind.Utc));

        if (query.DateKind == ExternalReturnDateKind.Returned)
            filter.Logistic_return_date = new V1TimeRange_return_date { Time_from = from, Time_to = till };
        else
            filter.Visual_status_change_moment = new V1TimeRange_visual_status { Time_from = from, Time_to = till };

        return filter;
    }

    public async Task<DateTime?> GetEarliestPostingDateAsync(CancellationToken ct)
    {
        var fbs = await ProbeEarliestPostingDateAsync(ExternalPostingScheme.Fbs, ct);
        var fbo = await ProbeEarliestPostingDateAsync(ExternalPostingScheme.Fbo, ct);

        if (fbs is null) return fbo;
        if (fbo is null) return fbs;
        return fbs < fbo ? fbs : fbo;
    }

    /// <summary>
    /// Walks whole windows backwards asking for the single oldest posting in each, and stops at the first
    /// one that is empty — a seller with no postings in a whole year had none before it either.
    /// </summary>
    private async Task<DateTime?> ProbeEarliestPostingDateAsync(ExternalPostingScheme scheme, CancellationToken ct)
    {
        var window = TimeSpan.FromDays(_options.PostingPeriodWindowDays);
        var to = DateTimeOffset.UtcNow;
        DateTime? earliest = null;

        for (var step = 0; step < _options.EarliestPostingProbeWindows; step++)
        {
            if (step > 0)
                await DelayBetweenPagesAsync(ct);

            var since = to - window;
            var page = await FetchPostingPageAsync(scheme, since, to, null, null, null, ct, limit: 1);

            if (page.Postings.Count == 0)
                break;

            var posting = page.Postings[0];
            // FBS postings carry no creation date of their own; in_process_at is the closest thing to one
            earliest = posting.CreatedAt ?? posting.InProcessAt ?? since.UtcDateTime;
            to = since;
        }

        return earliest;
    }

    private async Task<(List<ExternalPosting> Postings, string? Cursor)> FetchPostingPageAsync(
        ExternalPostingScheme scheme, DateTimeOffset since, DateTimeOffset to,
        IReadOnlyList<string>? statuses, IReadOnlyList<string>? postingNumbers, string? cursor,
        CancellationToken ct, int limit = PostingPageSize,
        (DateTimeOffset From, DateTimeOffset To)? statusChanged = null)
    {
        if (scheme == ExternalPostingScheme.Fbo)
        {
            var fbo = await api.PostingFboListAsync(
                new PostingFboListRequest
                {
                    Limit = limit,
                    Cursor = cursor,
                    // oldest first, so pages stay stable while new postings keep arriving
                    Sort_dir = PostingFboListRequestSortDirEnum.ASC,
                    Filter = new PostingFboListRequestFilter
                    {
                        Since = since,
                        To = to,
                        Statuses = statuses,
                        Posting_numbers = postingNumbers,
                    },
                    With = new PostingFboListRequestWith { Financial_data = true },
                }, ct);

            return ((fbo.Postings ?? []).Select(ToExternalPosting).OfType<ExternalPosting>().ToList(),
                fbo.Has_next == true ? fbo.Cursor : null);
        }

        var fbs = await api.PostingFbsListAsync(
            new PostingFbsListRequest
            {
                Limit = limit,
                Cursor = cursor,
                Sort_dir = PostingFbsListRequestSortDirEnum.ASC,
                Filter = new PostingFbsListRequestFilter
                {
                    Since = since,
                    To = to,
                    Statuses = statuses,
                    Last_changed_status_date = statusChanged is { } changed
                        ? new PostingFbsListRequestFilterLastChangedStatusDate { From = changed.From, To = changed.To }
                        : null,
                },
                With = new PostingFbsListRequestWith { Financial_data = true, Analytics_data = true },
            }, ct);

        return ((fbs.Postings ?? []).Select(ToExternalPosting).OfType<ExternalPosting>().ToList(),
            fbs.Has_next == true ? fbs.Cursor : null);
    }

    /// <summary>Ozon answers <c>PERIOD_IS_TOO_LONG</c> past a year, so a longer period is asked for in slices.</summary>
    private IEnumerable<(DateTimeOffset Since, DateTimeOffset To)> PeriodWindows(DateTime since, DateTime to)
    {
        var window = TimeSpan.FromDays(_options.PostingPeriodWindowDays);
        var cursor = new DateTimeOffset(DateTime.SpecifyKind(since, DateTimeKind.Utc));
        var end = new DateTimeOffset(DateTime.SpecifyKind(to, DateTimeKind.Utc));

        while (cursor < end)
        {
            var next = cursor + window;
            if (next > end)
                next = end;

            yield return (cursor, next);
            cursor = next;
        }
    }

    /// <summary>
    /// WMS statuses expanded back into Ozon's own vocabulary. Null asks for every status — the two lists
    /// answer with all of them when <c>filter.statuses</c> is omitted.
    /// </summary>
    private static IReadOnlyList<string>? ToRawStatuses(
        ExternalPostingScheme scheme, IReadOnlyList<MarketplaceOrderStatus>? statuses)
    {
        if (statuses is null || statuses.Count == 0)
            return null;

        var names = statuses.SelectMany(s => RawStatusesOf(scheme, s)).Distinct().ToList();
        return names.Count > 0 ? names : null;
    }

    /// <summary>
    /// What may be <b>asked for</b>, which is not the same set as what may be <b>answered</b> — see
    /// <see cref="ToOrderStatus"/>. FBO's vocabulary is a subset of FBS's: no carrier handover, no
    /// arbitration, no refusal on acceptance.
    /// </summary>
    private static string[] RawStatusesOf(ExternalPostingScheme scheme, MarketplaceOrderStatus status) =>
        (scheme, status) switch
        {
            (ExternalPostingScheme.Fbo, MarketplaceOrderStatus.AwaitingDeliver) => [AwaitingPackaging, AwaitingDeliver],
            (ExternalPostingScheme.Fbo, MarketplaceOrderStatus.AwaitingPackaging) => [],
            (_, MarketplaceOrderStatus.AwaitingPackaging) => [AwaitingPackaging],
            (_, MarketplaceOrderStatus.AwaitingDeliver) => [AwaitingDeliver],
            (ExternalPostingScheme.Fbo, MarketplaceOrderStatus.Delivering) => ["delivering"],
            // sent_by_seller is documented as a filter value and rejected as one by the live API, which
            // answers 400 listing what it really takes. It stays in ToOrderStatus: an answer may carry it.
            (_, MarketplaceOrderStatus.Delivering) => ["delivering", "driver_pickup"],
            (_, MarketplaceOrderStatus.Delivered) => ["delivered"],
            (ExternalPostingScheme.Fbo, MarketplaceOrderStatus.Cancelled) => ["cancelled"],
            (_, MarketplaceOrderStatus.Cancelled) => ["cancelled", "not_accepted"],
            (ExternalPostingScheme.Fbo, MarketplaceOrderStatus.Arbitration) => [],
            (_, MarketplaceOrderStatus.Arbitration) => ["arbitration", "client_arbitration"],
            _ => [],
        };

    public async Task<IReadOnlyList<ExternalPostingStatus>> GetPostingStatusesAsync(
        IReadOnlyList<string> postingNumbers, ExternalPostingScheme scheme, CancellationToken ct)
    {
        return scheme == ExternalPostingScheme.Fbo
            ? await GetFboPostingStatusesAsync(postingNumbers, ct)
            : await GetFbsPostingStatusesAsync(postingNumbers, ct);
    }

    /// <summary>
    /// Unlike its FBS counterpart, <c>/v3/posting/fbo/list</c> filters by posting number directly, so the
    /// detour through order numbers — and the unrelated postings it drags in — is not needed here.
    /// </summary>
    private async Task<IReadOnlyList<ExternalPostingStatus>> GetFboPostingStatusesAsync(
        IReadOnlyList<string> postingNumbers, CancellationToken ct)
    {
        var wanted = postingNumbers.Distinct().ToList();
        var statuses = new List<ExternalPostingStatus>(wanted.Count);

        var now = DateTimeOffset.UtcNow;
        var since = now.AddDays(-_options.PostingWindowPastDays);
        var to = now.AddDays(_options.PostingWindowFutureDays);

        var firstCall = true;

        foreach (var batch in wanted.Chunk(PostingNumberBatchSize))
        {
            string? cursor = null;

            do
            {
                if (!firstCall)
                    await DelayBetweenPagesAsync(ct);
                firstCall = false;

                var page = await FetchPostingPageAsync(
                    ExternalPostingScheme.Fbo, since, to, null, batch, cursor, ct);

                statuses.AddRange(page.Postings.Select(ToPostingStatus));
                cursor = page.Cursor;
            } while (!string.IsNullOrEmpty(cursor));
        }

        return statuses;
    }

    private static ExternalPostingStatus ToPostingStatus(ExternalPosting posting) =>
        new(posting.PostingNumber, posting.Status, posting.RawStatus, posting.RawSubstatus,
            posting.TrackingNumber, posting.Cancellation, posting.Items, posting.Dates);

    private async Task<IReadOnlyList<ExternalPostingStatus>> GetFbsPostingStatusesAsync(
        IReadOnlyList<string> postingNumbers, CancellationToken ct)
    {
        var wanted = postingNumbers.ToHashSet();
        var statuses = new List<ExternalPostingStatus>(wanted.Count);

        var now = DateTimeOffset.UtcNow;
        var since = now.AddDays(-_options.PostingWindowPastDays);
        var to = now.AddDays(_options.PostingWindowFutureDays);

        var firstBatch = true;

        foreach (var batch in wanted.Select(ToOrderNumber).Distinct().Chunk(OrderNumberBatchSize))
        {
            // the page delay guards pages inside a batch; batches need it just as much
            if (!firstBatch)
                await DelayBetweenPagesAsync(ct);
            firstBatch = false;

            string? cursor = null;
            var matched = 0;

            do
            {
                var response = await api.PostingFbsListAsync(
                    new PostingFbsListRequest
                    {
                        Limit = PostingPageSize,
                        Cursor = cursor,
                        Filter = new PostingFbsListRequestFilter
                        {
                            Order_numbers = batch,
                            Since = since,
                            To = to,
                        },
                        With = new PostingFbsListRequestWith { Financial_data = true, Analytics_data = true },
                    }, ct);

                foreach (var posting in response.Postings ?? [])
                {
                    // an order number pulls in all of its postings, including ones nobody asked about
                    if (posting.Posting_number is not { Length: > 0 } number || !wanted.Contains(number))
                        continue;

                    var financials = IndexFinancials(posting.Financial_data?.Products, p => p.Product_id);

                    statuses.Add(new ExternalPostingStatus(
                        number,
                        ToOrderStatus(posting.Status, ExternalPostingScheme.Fbs),
                        posting.Status,
                        posting.Substatus,
                        posting.Tracking_number,
                        ToCancellation(posting.Cancellation),
                        (posting.Products ?? [])
                            .Select(p => ToExternalPostingItem(p, financials))
                            .ToList(),
                        ToDates(posting)));
                    matched++;
                }

                cursor = response.Has_next == true ? response.Cursor : null;
                if (!string.IsNullOrEmpty(cursor))
                    await DelayBetweenPagesAsync(ct);
            } while (!string.IsNullOrEmpty(cursor));

            // a whole batch matching nothing reads as a broken filter, not as N forgotten postings
            if (matched == 0)
                logger.LogWarning("Ozon returned no postings for {Count} order number(s), first {OrderNumber}",
                    batch.Length, batch[0]);
        }

        return statuses;
    }

    /// <summary>
    /// <c>/v4/posting/fbs/list</c> filters by order, not by posting, and a posting number is its order
    /// number plus an index — <c>12345678-0012-1</c> belongs to <c>12345678-0012</c>.
    /// </summary>
    private static string ToOrderNumber(string postingNumber) =>
        postingNumber.LastIndexOf('-') is > 0 and var dash
            ? postingNumber[..dash]
            : postingNumber;

    /// <summary>
    /// Two calls: /v3/…/package-label/create raises an asynchronous task, /v2/…/package-label/get reports
    /// its progress and finally hands over a link to the file.
    /// </summary>
    /// <remarks>
    /// Creating a task twice for the same posting is idempotent — Ozon answers with the task it already
    /// has — so an unfinished task needs no bookkeeping here: the next call picks it back up.
    /// </remarks>
    public async Task<ExternalLabelDocument> GetPackageLabelAsync(
        IReadOnlyList<string> postingNumbers, CancellationToken ct)
    {
        var created = await api.PostingFbsPackageLabelCreateAsync(
            new PostingFbsPackageLabelCreateRequest { Posting_numbers = [.. postingNumbers] }, ct);

        var tasks = created.Tasks ?? [];
        if (tasks.Count == 0 || tasks[0].Task_id is not { } taskId)
        {
            logger.LogInformation("Ozon raised no label task for {Count} posting(s)", postingNumbers.Count);
            return NotReady();
        }

        // Only small_label has been seen in the wild. Anything else may lay the label out differently,
        // which would move the article overlay and break the scanit read — so it is worth hearing about.
        foreach (var task in tasks.Where(t => t.Task_type != SmallLabel))
            logger.LogWarning("Ozon raised a {TaskType} label task ({TaskId}) for {Count} posting(s)",
                task.Task_type, task.Task_id, postingNumbers.Count);

        if (tasks.Count > 1)
            logger.LogWarning("Ozon raised {TaskCount} label tasks for {Count} posting(s); using {TaskId}",
                tasks.Count, postingNumbers.Count, taskId);

        var attempts = Math.Max(1, _options.LabelPollAttempts);
        var pollDelay = Math.Max(0, _options.LabelPollDelayMs);

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            var state = await api.PostingFbsPackageLabelGetAsync(
                new PostingFbsPackageLabelGetRequest { Task_id = taskId }, ct);

            foreach (var unprinted in state.Status?.Unprinted_postings ?? [])
                logger.LogWarning("Ozon could not produce a label for {PostingNumber}: {Message}",
                    unprinted.Posting_number, unprinted.Message);

            switch (state.Status?.Code)
            {
                case "completed":
                    return await DownloadAsync(state, postingNumbers, ct);

                case "error":
                    throw new MarketplaceApiException(
                        "Ozon failed to produce the labels.", null,
                        $"{state.Error?.Code}: {state.Error?.Message}");
            }

            if (attempt < attempts)
                await Task.Delay(pollDelay, ct);
        }

        return NotReady();

        ExternalLabelDocument NotReady()
        {
            logger.LogInformation("Ozon has not produced labels for {Count} posting(s) yet", postingNumbers.Count);
            return new ExternalLabelDocument(false, postingNumbers, null, null);
        }
    }

    /// <summary>
    /// The file sits on a public CDN under a temporary path, so it is fetched without credentials and
    /// right away. Its Content-Type comes back as <c>application/octet-stream</c> and is not believed.
    /// </summary>
    private async Task<ExternalLabelDocument> DownloadAsync(
        PostingFbsPackageLabelGetResponse state, IReadOnlyList<string> postingNumbers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(state.File_url))
            throw new MarketplaceApiException(
                "Ozon reported the labels as ready without a file link.", null, null);

        using var http = httpClients.CreateClient(LabelDownloadClientName);
        using var response = await http.GetAsync(state.File_url, ct);

        if (!response.IsSuccessStatusCode)
            throw new MarketplaceApiException(
                "Ozon's label file could not be downloaded.", (int)response.StatusCode,
                Truncate(await response.Content.ReadAsStringAsync(ct)));

        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length < 4 || bytes[0] != '%' || bytes[1] != 'P' || bytes[2] != 'D' || bytes[3] != 'F')
            throw new MarketplaceApiException(
                "Ozon's label file is not a PDF.", null, Truncate(Encoding.UTF8.GetString(bytes)));

        logger.LogInformation(
            "Ozon produced labels for {Printed}/{Requested} posting(s)",
            state.Status?.Printed_postings_count, state.Status?.Postings_count);

        var unprinted = (state.Status?.Unprinted_postings ?? [])
            .Where(u => !string.IsNullOrWhiteSpace(u.Posting_number))
            .Select(u => new ExternalLabelFailure(u.Posting_number!, u.Message))
            .ToList();

        return new ExternalLabelDocument(true, postingNumbers, "application/pdf", bytes, unprinted);
    }

    private static string Truncate(string text) => text[..Math.Min(text.Length, 2000)];

    private ExternalPosting? ToExternalPosting(PostingFbsUnfulfilledListResponsePostings posting)
    {
        if (string.IsNullOrWhiteSpace(posting.Posting_number))
            return null;

        var financials = IndexFinancials(posting.Financial_data?.Products, p => p.Product_id);

        return new ExternalPosting(
            posting.Posting_number,
            posting.Order_number,
            ToOrderStatus(posting.Status, ExternalPostingScheme.Fbs),
            posting.Status,
            posting.Substatus,
            posting.Delivery_method?.Warehouse_id?.ToString(CultureInfo.InvariantCulture),
            posting.Delivery_method?.Name,
            // the generated type is DateTimeOffset; the DbContext converter only fixes Unspecified kinds
            posting.Shipment_date?.UtcDateTime,
            posting.In_process_at?.UtcDateTime,
            posting.Tracking_number,
            posting.Multi_box_qty is > 0 ? posting.Multi_box_qty.Value : 1,
            ToCancellation(posting.Cancellation),
            (posting.Products ?? [])
                .Select(p => ToExternalPostingItem(p, financials))
                .ToList(),
            LabelBarcode: NullIfBlank(posting.Scanit),
            Dates: new ExternalPostingDates(
                posting.Delivering_date?.UtcDateTime,
                posting.Shipment_date_without_delay?.UtcDateTime,
                posting.Analytics_data?.Delivery_date_begin?.UtcDateTime,
                posting.Analytics_data?.Delivery_date_end?.UtcDateTime));
    }

    // the history list and the unfulfilled one state the same dates under unrelated generated types
    private static ExternalPostingDates ToDates(PostingFbsListResponsePostings posting) => new(
        posting.Delivering_date?.UtcDateTime,
        posting.Shipment_date_without_delay?.UtcDateTime,
        posting.Analytics_data?.Delivery_date_begin?.UtcDateTime,
        posting.Analytics_data?.Delivery_date_end?.UtcDateTime);

    /// <summary>Ozon writes an absent scanit as an empty string, which is a value the domain has no use for.</summary>
    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// An FBO posting has no seller warehouse, no carrier and no packages of its own: Ozon ships it from
    /// its own stock, and <c>analytics_data.warehouse_id</c> names an Ozon warehouse that maps to nothing here.
    /// </summary>
    private ExternalPosting? ToExternalPosting(PostingFboListResponsePostings posting)
    {
        if (string.IsNullOrWhiteSpace(posting.Posting_number))
            return null;

        var financials = IndexFinancials(posting.Financial_data?.Products, p => p.Product_id);

        return new ExternalPosting(
            posting.Posting_number,
            posting.Order_number,
            ToOrderStatus(posting.Status, ExternalPostingScheme.Fbo),
            posting.Status,
            posting.Substatus,
            WarehouseExternalId: null,
            DeliveryMethodName: null,
            ShipmentDate: null,
            posting.In_process_at?.UtcDateTime,
            TrackingNumber: null,
            MultiBoxQty: 1,
            ToCancellation(posting.Cancellation, posting.Cancel_reason_id),
            (posting.Products ?? [])
                .Select(p => ToExternalPostingItem(p, financials))
                .ToList(),
            ExternalPostingScheme.Fbo,
            posting.Created_at?.UtcDateTime);
    }

    /// <summary>
    /// The history list, as opposed to the unfulfilled one: same payload, unrelated generated types, and
    /// no creation date — <c>filter.since</c>/<c>to</c> select on it but the response never states it.
    /// </summary>
    private ExternalPosting? ToExternalPosting(PostingFbsListResponsePostings posting)
    {
        if (string.IsNullOrWhiteSpace(posting.Posting_number))
            return null;

        var financials = IndexFinancials(posting.Financial_data?.Products, p => p.Product_id);

        return new ExternalPosting(
            posting.Posting_number,
            posting.Order_number,
            ToOrderStatus(posting.Status, ExternalPostingScheme.Fbs),
            posting.Status,
            posting.Substatus,
            posting.Delivery_method?.Warehouse_id?.ToString(CultureInfo.InvariantCulture),
            posting.Delivery_method?.Name,
            posting.Shipment_date?.UtcDateTime,
            posting.In_process_at?.UtcDateTime,
            posting.Tracking_number,
            posting.Multi_box_qty is > 0 ? posting.Multi_box_qty.Value : 1,
            ToCancellation(posting.Cancellation),
            (posting.Products ?? [])
                .Select(p => ToExternalPostingItem(p, financials))
                .ToList(),
            LabelBarcode: NullIfBlank(posting.Scanit),
            Dates: ToDates(posting));
    }

    // financial_data indexes products by product_id, which is the same number products[] calls sku
    private static Dictionary<long, T> IndexFinancials<T>(IEnumerable<T>? products, Func<T, long?> productId) =>
        (products ?? [])
            .Where(p => productId(p) is not null)
            .GroupBy(p => productId(p)!.Value)
            .ToDictionary(g => g.Key, g => g.First());

    // the two posting endpoints carry the same product and financial payloads under unrelated generated types
    private static ExternalPostingItem ToExternalPostingItem(
        PostingFbsUnfulfilledListResponsePostingsProducts product,
        IReadOnlyDictionary<long, PostingFbsUnfulfilledListResponsePostingsFinancialDataProducts> financials)
    {
        var f = product.Sku is { } sku && financials.TryGetValue(sku, out var found) ? found : null;

        return ToExternalPostingItem(
            sku: product.Sku,
            offerId: product.Offer_id,
            name: product.Name,
            quantity: product.Quantity,
            priceCurrency: product.Price?.Currency,
            customerPrice: f?.Customer_price,
            price: f?.Price,
            oldPrice: f?.Old_price,
            discountValue: f?.Total_discount_value,
            payout: f?.Payout,
            commissionAmount: f?.Commission?.Amount,
            commissionCurrency: f?.Commission?.Currency);
    }

    private static ExternalPostingItem ToExternalPostingItem(
        PostingFbsListResponsePostingsProducts product,
        IReadOnlyDictionary<long, PostingFbsListResponsePostingsFinancialDataProducts> financials)
    {
        var f = product.Sku is { } sku && financials.TryGetValue(sku, out var found) ? found : null;

        return ToExternalPostingItem(
            sku: product.Sku,
            offerId: product.Offer_id,
            name: product.Name,
            quantity: product.Quantity,
            priceCurrency: product.Price?.Currency,
            customerPrice: f?.Customer_price,
            price: f?.Price,
            oldPrice: f?.Old_price,
            discountValue: f?.Total_discount_value,
            payout: f?.Payout,
            commissionAmount: f?.Commission?.Amount,
            commissionCurrency: f?.Commission?.Currency);
    }

    private static ExternalPostingItem ToExternalPostingItem(
        PostingFboListResponsePostingsProducts product,
        IReadOnlyDictionary<long, PostingFboListResponsePostingsFinancialDataProducts> financials)
    {
        var f = product.Sku is { } sku && financials.TryGetValue(sku, out var found) ? found : null;

        return ToExternalPostingItem(
            sku: product.Sku,
            offerId: product.Offer_id,
            name: product.Name,
            quantity: (int?)product.Quantity,
            priceCurrency: product.Price?.Currency,
            // FBO financial_data states no customer_price; the line's own price is what the buyer paid
            customerPrice: product.Price,
            price: f?.Price,
            oldPrice: f?.Old_price,
            discountValue: f?.Total_discount_value,
            payout: f?.Payout,
            commissionAmount: f?.Commission?.Amount,
            commissionCurrency: f?.Commission?.Currency);
    }

    private static ExternalPostingItem ToExternalPostingItem(long? sku, string? offerId, string? name,
        int? quantity, string? priceCurrency, PostingMoney? customerPrice, decimal? price, decimal? oldPrice,
        decimal? discountValue, decimal? payout, decimal? commissionAmount, string? commissionCurrency) =>
        new(
            sku?.ToString(CultureInfo.InvariantCulture),
            offerId ?? "",
            name ?? "",
            quantity ?? 0,
            ParsePrice(customerPrice?.Amount),
            Trim(customerPrice?.Currency),
            ToMoney(price),
            ToMoney(oldPrice),
            ToMoney(discountValue),
            ToMoney(payout),
            // financial_data states no currency of its own for these; the line's own price carries it
            Trim(priceCurrency),
            ToMoney(commissionAmount),
            Trim(commissionCurrency));

    /// <summary>Money is stored to kopecks.</summary>
    private static decimal? ToMoney(decimal? value) =>
        value is { } amount ? Math.Round(amount, 2) : null;

    /// <summary>Ozon posting states collapsed to the WMS vocabulary. Unknown values are logged, not guessed.</summary>
    private MarketplaceOrderStatus ToOrderStatus(string? status, ExternalPostingScheme scheme)
    {
        switch (status)
        {
            // FBO packs at Ozon's own warehouse, so awaiting_packaging is the same "not moving yet" state
            case AwaitingPackaging when scheme == ExternalPostingScheme.Fbo:
                return MarketplaceOrderStatus.AwaitingDeliver;
            case AwaitingPackaging:
                return MarketplaceOrderStatus.AwaitingPackaging;
            case AwaitingDeliver:
                return MarketplaceOrderStatus.AwaitingDeliver;
            case "delivering" or "driver_pickup" or "sent_by_seller":
                return MarketplaceOrderStatus.Delivering;
            case "delivered":
                return MarketplaceOrderStatus.Delivered;
            case "cancelled" or "not_accepted":
                return MarketplaceOrderStatus.Cancelled;
            case "arbitration" or "client_arbitration":
                return MarketplaceOrderStatus.Arbitration;
            case "cancelled_from_split_pending":
                return MarketplaceOrderStatus.Split;
            default:
                logger.LogWarning(
                    "Ozon returned an unknown posting status {OzonPostingStatus}", status ?? "<null>");
                return MarketplaceOrderStatus.Unknown;
        }
    }

    // the two posting endpoints carry the same cancellation payload under two unrelated generated types
    private ExternalCancellation? ToCancellation(PostingFbsListResponsePostingsCancellation? cancellation) =>
        ToCancellation(cancellation?.Cancelled_after_ship, cancellation?.Cancellation_type,
            cancellation?.Cancel_reason, cancellation?.Cancel_reason_id);

    /// <summary>
    /// FBO states no <c>cancelled_after_ship</c> — there is no seller shipment to be after — and keeps the reason
    /// id on the posting rather than in the cancellation.
    /// </summary>
    private ExternalCancellation? ToCancellation(
        PostingFboListResponsePostingsCancellation? cancellation, long? reasonId) =>
        ToCancellation(null, cancellation?.Cancellation_type, cancellation?.Cancel_reason, reasonId);

    private ExternalCancellation? ToCancellation(
        PostingFbsUnfulfilledListResponsePostingsCancellation? cancellation) =>
        ToCancellation(cancellation?.Cancelled_after_ship, cancellation?.Cancellation_type,
            cancellation?.Cancel_reason, cancellation?.Cancel_reason_id);

    /// <summary>
    /// Ozon answers a live posting with an empty cancellation object rather than none — FBS with
    /// <c>cancelled_after_ship: false</c> in it, so that flag alone does not make a cancellation.
    /// </summary>
    private ExternalCancellation? ToCancellation(bool? afterShip, string? type, string? reason, long? reasonId)
    {
        var rawType = Trim(type);
        var trimmedReason = Trim(reason);

        if (afterShip is null or false && rawType is null && trimmedReason is null)
            return null;

        return new ExternalCancellation(afterShip, ToCancellationType(rawType), rawType, trimmedReason,
            ToLossReason(trimmedReason),
            reasonId is > 0 ? reasonId.Value.ToString(CultureInfo.InvariantCulture) : null);
    }

    private MarketplaceLossReason? ToLossReason(string? reason)
    {
        var category = OzonLossReasons.CategoryOf(reason);
        if (category == MarketplaceLossReason.Unknown)
            logger.LogWarning("Ozon returned an unknown cancellation or return reason {OzonLossReason}", reason);
        return category;
    }

    /// <summary>
    /// Ozon cancellation initiators collapsed to the WMS vocabulary. FBS spells them in lower case, FBO
    /// capitalised.
    /// </summary>
    private MarketplaceCancellationType ToCancellationType(string? type)
    {
        switch (type?.ToLowerInvariant())
        {
            case null:
                return MarketplaceCancellationType.NoData;
            case "seller":
                return MarketplaceCancellationType.Seller;
            case "client" or "customer":
                return MarketplaceCancellationType.Customer;
            case "ozon":
                return MarketplaceCancellationType.Marketplace;
            case "system":
                return MarketplaceCancellationType.System;
            case "delivery":
                return MarketplaceCancellationType.Delivery;
            default:
                logger.LogWarning("Ozon returned an unknown cancellation type {OzonCancellationType}", type);
                return MarketplaceCancellationType.Unknown;
        }
    }

    private ExternalReturn? ToExternalReturn(GetReturnsListResponseReturnsItem item)
    {
        if (item.Id is not { } id || Trim(item.Posting_number) is not { } postingNumber)
        {
            logger.LogWarning("Ozon returned a return without an id or posting number, id {OzonReturnId}", item.Id);
            return null;
        }

        var rawScheme = Trim(item.Schema);
        var rawKind = Trim(item.Type);
        var compensationId = item.Compensation_status?.Status?.Id;
        var rawStatus = Trim(item.Visual?.Status?.Sys_name);
        var reason = Trim(item.Return_reason_name);

        return new ExternalReturn(
            id.ToString(CultureInfo.InvariantCulture),
            postingNumber,
            item.Product?.Sku?.ToString(CultureInfo.InvariantCulture),
            item.Product?.Offer_id ?? "",
            ToReturnScheme(rawScheme),
            rawScheme,
            ToReturnKind(rawKind),
            rawKind,
            // one record is one exemplar, so a missing quantity still means a single unit
            item.Product?.Quantity ?? 1,
            ToMoney(item.Product?.Price?.Price),
            Trim(item.Product?.Price?.Currency_code),
            reason,
            ToLossReason(reason),
            RawReasonCode: null,
            rawStatus,
            Trim(item.Visual?.Status?.Display_name),
            rawStatus is not null && CancelledReturnStatuses.Contains(rawStatus),
            item.Visual?.Change_moment?.UtcDateTime,
            item.Logistic?.Return_date?.UtcDateTime,
            item.Logistic?.Final_moment?.UtcDateTime,
            ToCompensationStatus(compensationId),
            compensationId is > 0 ? item.Compensation_status?.Change_moment?.UtcDateTime : null,
            item.Source_id?.ToString(CultureInfo.InvariantCulture),
            item.Exemplars?.FirstOrDefault()?.Id?.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Ozon spells the scheme in mixed case — <c>Fbs</c>, <c>FBO</c> — so it is compared case-insensitively.</summary>
    private MarketplaceReturnScheme ToReturnScheme(string? schema)
    {
        switch (schema?.ToLowerInvariant())
        {
            case "fbs":
                return MarketplaceReturnScheme.Fbs;
            case "fbo":
                return MarketplaceReturnScheme.Fbo;
            default:
                logger.LogWarning("Ozon returned an unknown return schema {OzonReturnSchema}", schema ?? "<null>");
                return MarketplaceReturnScheme.Unknown;
        }
    }

    /// <summary>Ozon return types collapsed to the WMS vocabulary; its own <c>Unknown</c> is a technical return.</summary>
    private MarketplaceReturnKind ToReturnKind(string? type)
    {
        switch (type?.ToLowerInvariant())
        {
            case "cancellation":
                return MarketplaceReturnKind.Cancellation;
            case "fullreturn":
                return MarketplaceReturnKind.FullRefusal;
            case "partialreturn":
                return MarketplaceReturnKind.PartialRefusal;
            case "clientreturn":
                return MarketplaceReturnKind.CustomerReturn;
            case "unknown":
                return MarketplaceReturnKind.Unknown;
            default:
                logger.LogWarning("Ozon returned an unknown return type {OzonReturnType}", type ?? "<null>");
                return MarketplaceReturnKind.Unknown;
        }
    }

    private MarketplaceReturnCompensationStatus? ToCompensationStatus(int? id)
    {
        switch (id)
        {
            case null or 0:
                return null;
            case >= (int)MarketplaceReturnCompensationStatus.Sent
                and <= (int)MarketplaceReturnCompensationStatus.DecompensationSent:
                return (MarketplaceReturnCompensationStatus)id.Value;
            default:
                logger.LogWarning("Ozon returned an unknown compensation status {OzonCompensationStatus}", id);
                return null;
        }
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private Task DelayBetweenPagesAsync(CancellationToken ct) =>
        _options.PageDelayMs > 0 ? Task.Delay(_options.PageDelayMs, ct) : Task.CompletedTask;

    private static MarketplaceWarehouseKind ToKind(WarehouseListV2ResponseWarehouse warehouse) =>
        warehouse switch
        {
            { Is_express: true } => MarketplaceWarehouseKind.Express,
            { Is_rfbs: true } => MarketplaceWarehouseKind.Rfbs,
            _ => MarketplaceWarehouseKind.Fbs,
        };

    /// <summary>Ozon warehouse states as shown in the seller cabinet. Anything else is treated as unusable.</summary>
    private MarketplaceWarehouseStatus ToStatus(string? status)
    {
        switch (status)
        {
            case "created":
                return MarketplaceWarehouseStatus.Active;
            case "disabled":
                return MarketplaceWarehouseStatus.Inactive;
            // known-unusable states are expected; anything else means Ozon extended the vocabulary
            case "new" or "disabled_due_to_limit" or "blocked" or "error":
                return MarketplaceWarehouseStatus.Unavailable;
            default:
                logger.LogWarning(
                    "Ozon returned an unknown warehouse status {OzonWarehouseStatus}, treating it as unavailable",
                    status ?? "<null>");
                return MarketplaceWarehouseStatus.Unavailable;
        }
    }

    private static ExternalCard? ToExternalCard(V3GetProductInfoListResponseItem item)
    {
        if (item.Id is not { } productId)
            return null;

        return new ExternalCard(
            productId.ToString(CultureInfo.InvariantCulture),
            item.Sku?.ToString(CultureInfo.InvariantCulture),
            item.Offer_id ?? "",
            item.Name ?? "",
            item.Barcodes?.Where(b => !string.IsNullOrWhiteSpace(b)).ToList() ?? [],
            item.Primary_image?.FirstOrDefault() ?? item.Images?.FirstOrDefault(),
            ParsePrice(item.Price),
            item.Currency_code,
            item.Is_archived == true || item.Is_autoarchived == true);
    }

    private static decimal? ParsePrice(string? price) =>
        decimal.TryParse(price, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
}
