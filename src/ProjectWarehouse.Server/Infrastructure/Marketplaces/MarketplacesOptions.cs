namespace ProjectWarehouse.Server.Infrastructure.Marketplaces;

public class MarketplacesOptions
{
    public const string SectionName = "Marketplaces";

    /// <summary>Data Protection key ring location. Losing it makes stored API keys undecryptable.</summary>
    public string KeyRingPath { get; set; } = "/keys";

    /// <summary>Quartz cron of the job that picks accounts due for a background sync.</summary>
    public string SyncScanCron { get; set; } = "0 * * * * ?";

    /// <summary>When false the scan job still fires but queues nothing; read on every run, so it can be flipped live.</summary>
    public bool SyncScanEnabled { get; set; } = true;

    public int DefaultSyncIntervalMinutes { get; set; } = 30;

    public OzonOptions Ozon { get; set; } = new();

    public WildberriesOptions Wildberries { get; set; } = new();

    public YandexMarketOptions YandexMarket { get; set; } = new();

    public LabelsOptions Labels { get; set; } = new();
}

public class LabelsOptions
{
    /// <summary>Articles printed along the label edge before collapsing the rest into "+N".</summary>
    public int MaxArticlesOnLabel { get; set; } = 3;

    public string FontResourceName { get; set; } = "ProjectWarehouse.Server.Resources.Fonts.LabelFont.ttf";

    public double FontSize { get; set; } = 8;

    /// <summary>Where the article lines go, per label format — each one leaves its free space elsewhere.</summary>
    public LabelLayoutsOptions Layouts { get; set; } = new();

    // Retention after the latest shipment, delivery or cancellation; fetched time if all are absent.
    public int CacheTtlDays { get; set; } = 7;

    public string GcCron { get; set; } = "0 15 3 * * ?";

    /// <summary>Orders one <c>POST /api/orders/labels</c> call may ask for; a bigger job is a misclick.</summary>
    public int MaxOrdersPerJob { get; set; } = 1000;
}

public class LabelLayoutsOptions
{
    /// <summary>Ozon's label carrying the <c>ii…</c> scanit barcode.</summary>
    public LabelLayout OzonScanitLabel { get; set; } = new();

    /// <summary>
    /// Ozon's label carrying the posting number instead of a scanit — printed for accounts without the beta
    /// labels and for postings of more than one unit. Its content is rotated, and the bottom-left corner
    /// sits on the posting number.
    /// </summary>
    public LabelLayout OzonPostingLabel { get; set; } = new() { TextCorner = LabelTextCorner.TopRight };

    /// <summary>
    /// Wildberries sticker, scaled down to the right of its page by <see cref="WildberriesOptions.StickerScale"/>:
    /// the sticker itself has no free corner, so the article runs up the strip left of it, beside the WB logo.
    /// </summary>
    public LabelLayout WildberriesSticker { get; set; } = new() { TextCorner = LabelTextCorner.LeftEdge, MarginX = 4 };

    public LabelLayout YandexMarketLabel { get; set; } = new() { TextCorner = LabelTextCorner.LeftEdge, MarginX = 4 };

    public LabelLayout For(LabelKind kind) => kind switch
    {
        LabelKind.OzonScanitLabel => OzonScanitLabel,
        LabelKind.OzonPostingLabel => OzonPostingLabel,
        LabelKind.WildberriesSticker => WildberriesSticker,
        LabelKind.YandexMarketLabel => YandexMarketLabel,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}

public class LabelLayout
{
    /// <summary>Page corner the article lines are written into.</summary>
    public LabelTextCorner TextCorner { get; set; } = LabelTextCorner.BottomLeft;

    /// <summary>Distance from the corner's vertical page edge, in points.</summary>
    public double MarginX { get; set; } = 6;

    /// <summary>Distance from the corner's horizontal page edge, in points.</summary>
    public double MarginY { get; set; } = 6;

    public LabelTextArea? TextArea { get; set; }
}

public class LabelTextArea
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}

// stored in MarketplaceOrder.LabelKind — never renumber
public enum LabelKind
{
    OzonScanitLabel = 0,
    OzonPostingLabel = 1,
    WildberriesSticker = 2,
    YandexMarketLabel = 3,
}

public enum LabelTextCorner
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,

    /// <summary>Along the left edge, reading bottom to top and centred on the page height.</summary>
    LeftEdge,
}

public class YandexMarketOptions
{
    public double LabelScale { get; set; } = 0.92;
    public int TimeoutSeconds { get; set; } = 60;
    public int PageDelayMs { get; set; } = 200;
    public int ImportWindowPastDays { get; set; } = 14;
    public int ImportOverlapHours { get; set; } = 24;
    public int EarliestPostingProbeWindows { get; set; } = 120;
    public int LabelBatchSize { get; set; } = 20;
    public int ReportPollDelayMs { get; set; } = 1500;
    public int ReportTimeoutSeconds { get; set; } = 360;
    public int ReportRequestDelayMs { get; set; } = 120000;
    public int AccrualsOverlapDays { get; set; } = 14;
    public int AccrualsFullPassIntervalHours { get; set; } = 24;
    public int MaxDownloadBytes { get; set; } = 64 * 1024 * 1024;
}

public class OzonOptions
{
    public string BaseUrl { get; set; } = "https://api-seller.ozon.ru";

    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>Pause between pages, on top of the resilience handler's 429 handling.</summary>
    public int PageDelayMs { get; set; } = 200;

    /// <summary>
    /// Retries of a 429 answer. The finance methods keep refusing for a few seconds once the limit is hit,
    /// so the standard handler's three quick retries run out before it lifts.
    /// </summary>
    public int RateLimitRetryAttempts { get; set; } = 6;

    /// <summary>First pause after a 429; each next retry waits twice as long.</summary>
    public int RateLimitRetryDelayMs { get; set; } = 2000;

    /// <summary>
    /// Postings per label task. Ozon's own ceiling is 1000; the default stays well under it because the
    /// label methods are in beta and one task is only as fast as its slowest posting.
    /// </summary>
    public int LabelBatchSize { get; set; } = 100;

    /// <summary>
    /// A failed label batch larger than this is halved and each half retried; at or below it the postings
    /// are retried one at a time. Keeps a single bad posting from costing a request per posting in the batch.
    /// </summary>
    public int LabelSplitThreshold { get; set; } = 10;

    /// <summary>
    /// How long a label task is waited on before the batch is reported as not ready. Ozon documents
    /// 45–60 seconds after packing, but a task raised for an already packed posting completes in a
    /// couple of seconds — so the wait is short and the caller retries rather than holding a request open.
    /// </summary>
    public int LabelPollAttempts { get; set; } = 6;

    public int LabelPollDelayMs { get; set; } = 1500;

    /// <summary>
    /// Half-widths of the mandatory cutoff window on /v4/posting/fbs/unfulfilled/list, in days.
    /// Ozon rejects the call without one ("either filter.cutoff or filter.delivering_date must be
    /// specified") even though its spec marks no filter field as required. Cutoff is the assembly
    /// deadline, which for awaiting_deliver postings sits near today, so the window is deliberately
    /// far wider than needed: broadening it costs nothing — the status filter is what narrows the
    /// result — while a narrow one would silently drop a posting at the edge.
    /// </summary>
    public int CutoffWindowPastDays { get; set; } = 90;

    public int CutoffWindowFutureDays { get; set; } = 180;

    /// <summary>
    /// Half-widths of the mandatory <c>since</c>/<c>to</c> window on /v4/posting/fbs/list, in days.
    /// The status catch-up asks about postings by order number, so the window only has to be wide
    /// enough not to cut one off; Ozon caps the period at a year, which is what the two together
    /// stay under. A posting outside the window comes back as absent, i.e. as forgotten.
    /// </summary>
    public int PostingWindowPastDays { get; set; } = 330;

    public int PostingWindowFutureDays { get; set; } = 30;

    /// <summary>
    /// Width of one <c>since</c>/<c>to</c> slice when listing postings over an explicit period. Ozon
    /// answers <c>PERIOD_IS_TOO_LONG</c> past a year, so a longer request is cut into slices of this many
    /// days. Same ceiling as <see cref="PostingWindowPastDays"/>, and kept under a year for the same reason.
    /// </summary>
    public int PostingPeriodWindowDays { get; set; } = 330;

    /// <summary>
    /// How far back the "when did this account start selling" probe walks, in
    /// <see cref="PostingPeriodWindowDays"/> slices. It stops early at the first empty slice; this is only
    /// the ceiling on how many calls one probe may cost.
    /// </summary>
    public int EarliestPostingProbeWindows { get; set; } = 5;

    /// <summary>
    /// How far back the background FBO import looks on an account it has never imported before. Afterwards
    /// the period starts from <see cref="Domain.MarketplaceAccount.FboPostingsSyncedAt"/> instead.
    /// </summary>
    public int FboImportWindowPastDays { get; set; } = 14;

    /// <summary>
    /// How far before the last import the background FBO import starts anyway. A posting can surface in
    /// Ozon's list later than it was created — replicas lag and its clock is not ours — and a period
    /// beginning exactly at the last import would miss it for good, since no later period covers it
    /// either. The cost of the overlap is re-reading that much of the period every run.
    /// </summary>
    public int FboImportOverlapHours { get; set; } = 6;

    /// <summary>
    /// How old, by creation date, an FBS posting the background import still picks up may be. The import asks
    /// by status change date, but Ozon insists on a creation period as well, so it has to outlast the
    /// longest delivery.
    /// </summary>
    public int FbsImportWindowPastDays { get; set; } = 60;

    /// <summary>Same guarantee as <see cref="FboImportOverlapHours"/>, for FBS status changes.</summary>
    public int FbsImportOverlapHours { get; set; } = 6;

    /// <summary>
    /// How far back the background return import looks on an account it has never imported before. Afterwards
    /// the period starts from <see cref="Domain.MarketplaceAccount.ReturnsSyncedAt"/> instead.
    /// </summary>
    public int ReturnsImportWindowPastDays { get; set; } = 14;

    /// <summary>Same guarantee as <see cref="FboImportOverlapHours"/>, for the stream of return status changes.</summary>
    public int ReturnsImportOverlapHours { get; set; } = 6;

    /// <summary>
    /// Pause between calls to /v1/finance/accrual/by-day. It is asked once per day of the period, and at the
    /// generic <see cref="PageDelayMs"/> Ozon answers 429 within a handful of calls.
    /// </summary>
    public int AccrualRequestDelayMs { get; set; } = 1000;

    /// <summary>
    /// Pause between windows of /v1/finance/products/buyout. Its quota is far below the journal's: a few calls a
    /// second apart get through, then 429 lasts past a minute of backoff.
    /// </summary>
    public int BuyoutRequestDelayMs { get; set; } = 30000;

    /// <summary>
    /// Pause before the first /v1/finance/products/buyout call of a read that follows the accrual journal,
    /// which shares the finance rate limit.
    /// </summary>
    public int BuyoutAfterAccrualDelayMs { get; set; } = 60000;

    /// <summary>
    /// Moscow hour a 429 from /v1/finance/products/buyout pauses the account's buyout reads until. The refusal
    /// outlasts hours of calls while every attempt keeps it alive, and its <c>Retry-After</c> says one second.
    /// </summary>
    public int BuyoutsPauseResetHour { get; set; } = 4;

    /// <summary>
    /// Shortest pause after a buyout 429, for a refusal just before <see cref="BuyoutsPauseResetHour"/>: a few
    /// minutes of quiet would not end it.
    /// </summary>
    public int BuyoutsMinPauseMinutes { get; set; } = 60;

    /// <summary>How far back the accrual sync looks on an account it has never read before.</summary>
    public int AccrualsImportWindowPastDays { get; set; } = 14;

    /// <summary>
    /// How many days before today the daily full pass re-reads. Ozon posts a sale reversal and its return
    /// logistics up to about ten days after the sale, and posts accruals under past dates.
    /// </summary>
    public int AccrualsOverlapDays { get; set; } = 14;

    /// <summary>How often the full pass over <see cref="AccrualsOverlapDays"/> runs; runs in between read two days.</summary>
    public int AccrualsFullPassIntervalHours { get; set; } = 24;
}

public class WildberriesOptions
{
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>Pause between pages, on top of the resilience handler's 429 handling.</summary>
    public int PageDelayMs { get; set; } = 300;

    public int RateLimitRetryAttempts { get; set; } = 5;

    /// <summary>First pause after a 429; each next retry waits twice as long.</summary>
    public int RateLimitRetryDelayMs { get; set; } = 2000;

    /// <summary>
    /// How far back, by creation date, assembly tasks are listed to find the ones still in <c>new</c> or
    /// <c>confirm</c>. /api/v3/orders takes at most 30 days per call and has no status filter.
    /// </summary>
    public int ActiveTasksWindowDays { get; set; } = 30;

    /// <summary>
    /// Pause between pages of the realization report detail. WB allows one call a minute per seller, and its
    /// 429 is not worth spending the retry budget on.
    /// </summary>
    public int ReportRequestDelayMs { get; set; } = 61000;

    /// <summary>
    /// Cap on one realization report page, body included: the body is read outside the resilience handler,
    /// and WB can stall it without closing the connection.
    /// </summary>
    public int ReportTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// Rows per realization report page, at most 100 000. A row is about 2 KB of uncompressed JSON and WB sends
    /// well under 100 KB/s, so a page must fit <see cref="ReportTimeoutSeconds"/> with room to spare.
    /// </summary>
    public int ReportPageSize { get; set; } = 5_000;

    /// <summary>
    /// How far back from the end of the asked period the realization report is read. The weekly report comes out
    /// on Monday for the week before, so a run asking for the last couple of days would otherwise never see it.
    /// </summary>
    public int AccrualsLookbackDays { get; set; } = 14;

    /// <summary>
    /// How far back the item-returns report is read on every pass, whatever the period asked for. The report has
    /// no change date, so a return's later status and a task archived after the first read only show up by
    /// reading it again.
    /// </summary>
    public int ReturnsLookbackDays { get; set; } = 90;

    /// <summary>
    /// How far back the statistics report is read to catch up FBW statuses. It has no filter by unit, and an open
    /// unit unchanged for longer is left out of the answer. WB keeps an order for 90 days, so a shorter depth only
    /// strands open units the report still knows.
    /// </summary>
    public int FboStatusLookbackDays { get; set; } = 90;

    /// <summary>Tasks per sticker request; WB's ceiling is 100.</summary>
    public int LabelBatchSize { get; set; } = 100;

    /// <summary>
    /// Share of the 58×40 mm page the sticker keeps, anchored to the right edge. The sticker has no free corner,
    /// so the strip left on the left carries one line of article.
    /// </summary>
    public double StickerScale { get; set; } = 0.92;
}
