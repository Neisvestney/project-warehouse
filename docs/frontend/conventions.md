# Общие правила, телеметрия и склонение слов

[Фронтенд](README.md)

## Cross-cutting conventions

## Date-only values

The API's `DateOnly` fields travel as `yyyy-MM-dd` strings. Never feed those to `new Date(...)` — the built-in
parser reads a bare date as **UTC midnight**, so anyone west of UTC sees the previous day. Use `parseDateOnly`
(or `formatDateOnly`) from `@/utils/dateOnly`, which builds the date in local time.

The mirror case is server-side day cutting: an endpoint that turns a `DateTime` into a day (statistics, the
calendar, the stock forecast) decides the zone itself. The client's part is one request interceptor in
`setupApiClient` that sends `X-Time-Zone: <IANA id>`, recomputed per request so a session left open across a
DST transition starts sending the new value on its own; the zone actually applied comes back on the response
as `timeZoneId`, and it is not always the one that was sent — a warehouse with its own zone wins. See
[stock-forecast-specification.md](../stock-forecast-specification.md#резолвер-пояса).

## Таблицы на узких экранах

A dense `Table` — a chip column, an editable quantity field, an action icon — does not fit a phone: the row
either overflows the `Paper` or squeezes every column to one word. Such a table renders a card list instead
below `theme.breakpoints.down("sm")` (`useMediaQuery`), one outlined `Paper` per row: the identity of the row
(link plus type chip) on top, the numbers as `caption` label + value pairs underneath, the row action as an
icon in the top-right corner. The row's own click target (a drawer, a details view) moves onto the card, so
every interactive control inside it stops propagation, exactly as the cells did.

The same breakpoint turns an inline "add" form (`direction="row"` select + quantity + button) into a column,
otherwise the select collapses to a few characters. `ReceiptItemsSection` and the order page's
`OrderComponentsTable` / `OrderBoxesSection` are the worked examples.

## Inline error branches

A page fetching one entity by id renders `<NotFound />` for a 404 and `<QueryError error={…} />` for anything
else, and sets both `suppressGlobalError` and `suppressGlobalNotFound` on that query so the global modal does
not appear alongside the inline state. Error screens are shown **only on the initial load** — `isRefetchError`
is ignored, so a transient network blip does not replace visible data with an error screen.

```tsx
if (query.isError)
  return isNotFoundError(query.error) ? <NotFound /> : <QueryError error={query.error} />;
```

## Номер отправления

`formatPostingNumber(postingNumber, color?)` from `@/utils/postingNumberUtils` returns a `ReactNode` where the last 4
digits of the first segment sit on a bold plate —
that's the part warehouse staff actually reads off a label. `0132298262-0184-1` → `013229**8262**-0184-1`,
`43468002-0359-1` → `4346**8002**-0359-1`, `1234567890` → `123456**7890**`. Strings that don't start with at least
4 digits are returned unchanged; `null`/`undefined`/`""` give `null`.

Used everywhere a posting number is rendered: the `postingNumber` extra column in `OrdersFbsPage`, the
**Отправление** row in `OrderMetaSection`, and the failure list in `SkippedOrdersList` (there it sits inside the
existing `<b>`, so the whole number stays bold and the 4 digits keep the plate).

The optional `color` is the marketplace palette key from `MARKETPLACE_TYPE_COLORS` (`ozon`, `wb`, `ym`):
the plate uses its `main` background and `contrastText` text in either theme. Order lists, order details,
assembly order summaries and payout postings supply this key. Without marketplace context, the plate uses
`text.primary` background and `background.paper` text.

`formatLabelBarcode(labelBarcode, color?)` from the same module formats the number printed on the label (`labelBarcode`:
the Ozon scanit, `ii` + 11 digits, or the Wildberries sticker number, `partA` + `partB`) with the same highlight
plate, applied to the last 4 digits of the whole string: `ii50082087036` → `ii5008208**7036**`,
`2316489753` → `231648**9753**`. Strings that don't end with 4 digits are returned unchanged;
`null`/`undefined`/`""` give `null`. The barcode is filled only once the label exists (Ozon states it from
`awaiting_deliver`, Wildberries with the sticker or in the archive), so every call site skips it when empty: the **Номер с этикетки** row in `OrderMetaSection` (right after
**Отправление**, monospace), a second `caption`-sized monospace line under the posting number in the
`postingNumber` column of `OrdersFbsPage`, and `PostingNumberLabel` in the `OrdersAssemblyPage` summary, which
shows the barcode in place of the posting number. Both rows of `OrderMetaSection` are `CopyableText`, which copies
the raw string while showing the highlighted one.

## Resolving catalog ids

`hooks/useCatalogItemsByIds(ids)` turns a set of catalog item ids into `CatalogItemSelectDto`s and returns
`{items: Map<string, CatalogItemSelectDto>, isLoading, isError}`. Use it wherever a component holds ids and
has to show items — a selection restored from a URL, the members of a variation, the value of a single-value
picker. It posts `POST /api/catalog/for-select/by-ids`, so a hundred ids cost one request rather than a
hundred; the ids are deduplicated and sorted before they become the query key, so the same set in a different
order is a cache hit, and anything past the server's 500-id cap is split into further requests.

An id the server does not know is simply missing from `items` — that is not an error, and callers render
their own placeholder for it (`StockMovementsPage` shows «…» until the name arrives).

## Invalidating by operation

Generated query keys are one object — `[{_id, baseUrl, path?, query?}]` — so a filter built from a subset of
those fields partially matches every variant of an operation, including paginated ones whose `query` differs
per page. `byOperation(id, match?)` from `@/utils/queryKeys` builds it:

```typescript
void queryClient.invalidateQueries({
  queryKey: byOperation("marketplacesGetSyncRuns", {path: {id: accountId}}),
});
```

## Downloading a generated file

`utils/downloadUtils.ts` has the two ways of handing a generated file to the browser:

- `saveBlob(blob, fileName)` — `createObjectURL` plus an anchor with `download`. The save mechanism, and the
  only thing that works on native: the WebView cannot render a PDF inline, so the file goes to the system app
  ([native-client.md](../native-client.md)).
- `reserveBlobTab()` — for a document the user just looks at and prints. It returns `{show, close}`: `show`
  puts the blob into the tab, `close` drops it when the file never arrived. Call it **synchronously from the
  click**, before the request — a `window.open` after an `await` has no user gesture behind it and gets blocked.
  The reserved tab is `about:blank` on this origin, so it gets a spinner page written into it while the request
  runs instead of sitting empty.
  It falls back to `saveBlob` on `Capacitor.isNativePlatform()` and when the popup is blocked anyway, so call
  sites need no platform branch of their own. The object URL is never revoked: the tab reads it for as long as
  it stays open, and closing the tab frees the blob.
- `withTimestamp(fileName)` — `labels.pdf` → `labels-2026-08-28_14-05-09.pdf`. Wrap the name before handing it
  over so repeated saves land as separate files instead of `labels (1).pdf`.

Binary endpoints are called through the generated SDK function directly with `parseAs: "blob"` (the
generator's response types for binary responses are unreliable — same reason as `useFileBlobUrl`). That makes
the **error** body a Blob too, so `resolveErrorMessage` cannot read it: unwrap it with
`parseProblemFromBlob(error)` from `utils/blobErrorUtils.ts` first.

## Telemetry

OpenTelemetry traces and logs, shipped to `/api/telemetry/*` under the existing JWT. The design and the
server side live in [observability-specification.md](../observability-specification.md); what matters at a call
site is which module to import.

| Module | Depends on | Use it for |
|--------|-----------|------------|
| `hooks/useOperationMutation.ts` | `@opentelemetry/api` | A mutation that *is* a warehouse operation — the common case |
| `services/withOperationSpan.ts` | `@opentelemetry/api` | An operation that sends more than one request |
| `services/telemetryLogs.ts` | `@opentelemetry/api-logs` | Emitting a log record; installing the global error capture |
| `services/telemetry.ts` | the whole Web SDK | Nothing — it is loaded once from `main.tsx` and imported nowhere else |
| `services/currentPage.ts` | nothing | Nothing — `TelemetryRouteLogger` feeds it, the three modules above read it |
| `services/currentUser.ts` | nothing | Nothing — reads `user.*` off the access token for the three modules above |

The first two are in the initial bundle and are safe to import from any component. The third is ~70 KB gzip
and is pulled in by a dynamic `import()` after the first render, so **never import it statically** — that
undoes the split and puts the SDK back in the critical path.

Both light modules work before the SDK has loaded, which is the point of the split: `trace.getTracer()`
without a registered provider returns a no-op and runs the callback untouched, and log records wait in a
100-entry ring buffer until the exporter is attached.

`fetch` is instrumented automatically, so the generated `@hey-api` client and the SSE wrapper need no
wrapping — a request made anywhere already carries `traceparent` to the backend. What is not automatic is the
**operation** a request belongs to:

```tsx
const mutation = useOperationMutation(
  "order.self_assign",
  {...ordersBatchSelfAssignMutation(), meta: {suppressGlobalError: true}, onSuccess},
  (variables) => ({"order.count": variables.body?.orderIds.length ?? 0}),
);
```

An operation that sends several requests calls the helper directly and spreads `op` into each of them —
including into the variables of an existing mutation, which are themselves request options:

```tsx
await withOperationSpan("receipt.post", {"document.id": id}, async (op) => {
  await uploadScan({body: form, ...op});
  await postReceiptMutation.mutateAsync({path: {id}, ...op});
});
```

Rules that are not obvious from the code:

- **`op` is what puts a request inside the operation.** A call that does not get it still works, but its span
  lands in a trace of its own. Parallel calls sharing one `op` are fine — the context travels as a value, so
  there is nothing to race over.
- **`mutateAsync`, never `mutate`.** `mutate()` returns nothing and does not wait, so the span would end
  before anything was sent. The hook exists precisely because it wraps `mutationFn` instead.
- **Never swap the client's `fetch` for the duration** (`client.setConfig({fetch})`). That is ambient state:
  with `staleTime: 0` and refetch-on-focus, any background query that starts inside the window would attach
  itself to the operation.
- **One span per user action, not per business process.** Handing an order to assembly and finishing it are
  two actions minutes apart on different screens; tie them together with a shared attribute
  (`assembly_task.id`), not with one long-lived span.

Errors are handled by the helper — it marks the span `ERROR`, records the exception and rethrows, so the
calling code knows nothing about telemetry beyond the operation name. Operation spans are `SpanKind.CLIENT`.

Every span and every log record also carries `app.page`, the screen the user was on, and `user.id` /
`user.name`, taken from the access token — the same names the server writes, so one filter finds both sides
of a trace. Both are stamped centrally, from `services/currentPage.ts` and `services/currentUser.ts`, and
need nothing at the call site.

## `pluralUtils`

Russian pluralization of counters. Forms are picked by `Intl.PluralRules("ru-RU")`, not by hand-rolled
`% 10` / `% 100` arithmetic.

```ts
plural(n, forms)        // → one form: "задания"
pluralCount(n, forms)   // → "2 задания" (the number via toLocaleString("ru-RU"))
```

`PluralForms` is `{one, few, many}`: `one` — 1, 21, 31…; `few` — 2-4, 22-24…; `many` — 0, 5-20, 25-30…

CLDR puts fractional values in the `"other"` category, which `PluralForms` does not have — `plural()` folds it
into `few`, because «1,5 задания» is the correct Russian. Do not replace this with `forms[category]`
indexing: that silently returns `undefined`.

`NOUNS` is the shared dictionary of nouns **in the nominative case** (`task`, `order`, `item`, `position`, `card`, `article`, `itemType`, `box`).
Add a word here rather than to a component when a counter is reused.

The forms are arbitrary strings, so in phrases that require verb or adjective agreement, decline the whole
phrase:

```ts
pluralCount(n, {
  one: "позиция будет удалена",
  few: "позиции будут удалены",
  many: "позиций будут удалены",
});
```

A word in an oblique case (e.g. after «для» — «для 2 **заданий**») does **not** go into `NOUNS`, which holds
nominative forms only. Declare such forms as a constant next to the call site (see `TASKS_GENITIVE` in
`BatchAssemblyDialog.tsx`). Abbreviations — `шт.`, `поз.`, `комп.`, `м`, `мин` — are left alone; they do not
decline.

### Pluralization inside error templates

Error texts are strings in `errorCodeMessages` / `errorCodeArgMessages`, where there is nowhere to call
`pluralCount`, so the forms are declared inside the placeholder itself and expanded by `interpolateArgs`:

```ts
"{count}"                              // → "3"           — the value as-is
"{count:заказа|заказов|заказов}"       // → "3 заказов"   — pluralCount with one|few|many
```

The grammatical case lives in the template, not in the dictionary: «для 1 **заказа**» and «1 **заказ**» are
different forms of one word, and `NOUNS` (nominative) cannot supply oblique ones. The forms after the colon are
arbitrary strings, so a whole phrase can be made to agree.

`hasAllArgs` reads the key name from the same regex, so the detailed variant of a message is still enabled only
when the server sent every argument. A malformed directive (fewer than three forms) degrades to the bare value
rather than crashing the render. Abbreviations (`симв.`) still need no pluralization — only whole words decline.
