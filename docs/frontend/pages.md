# Страницы пользователей и печать

[Фронтенд](README.md)

## Pages

Only pages whose behaviour cannot be read off the file are described here. Everything else is a
list/create/detail page built from the standard parts: `PageGenericHeader` + `SearchInput` + `FiltersBar` +
`DataTableContainer`, with state in URL params via the hooks in [frontend-state.md](../frontend-state.md).

## User pages

`UsersPage` / `UserViewPage` / `UserCreatePage` / `UserEditPage` (under `/settings/employees`) and
`MyProfilePage` (`/profile`) are the standard list + detail + form triple over the same entity; they differ only
in which id they read and which permission gates them (`users.view`, `users.create`, `users.edit_profile`, and
`users.manage_roles_and_permissions` for the roles/permissions block of the edit form). Two details are not
obvious from the files: `UserEditPage` refetches on window focus with `keepDirtyValues: true`, so a background
refresh never overwrites unsaved edits, and both password dialogs (`ChangePasswordDialog` — self-service in
`MyProfilePage`, admin reset in `UserViewPage`) disable backdrop-click dismissal while the mutation is pending.

`HomePage` renders its navigation cards from `AppEntity[]` returned by `/api/home`, resolved through
`resolveEntity` from `appEntityUtils` — adding a card is a backend change, not a frontend one. It is also the
scan entry point: a camera FAB on narrow screens and the hardware scanner both open the
[`GlobalSearchModal`](navigation.md#globalsearchmodal) through `useGlobalSearch()`.

`AppEvents` uses a monthly calendar on desktop and three day cards below the `sm` breakpoint, newest first.
The mobile range ends today by default; navigation shifts it by three days in either direction, including
across month boundaries. Its last day is stored in `eventDay` (`yyyy-MM-dd`), independently of the desktop
`month` param; today is omitted from the URL. Both views use `/api/events` and `resolveEntity` for event
titles, status colors and document links.
В календаре и в мобильных карточках нажатие на группу FBS открывает
[заказы за день события](../domains/orders/operations.md#фильтры-списка).
Mobile cards reserve 232 px while collapsed and show as many complete content-sized event rows as fit
above the reserved button area. «Ещё» shows the hidden event count and expands the full list and clipped
titles, while «Свернуть» restores the fixed height. The last completed range keeps its dates and events
during fetching. Loading and error indicators are positioned over the cards without taking layout space;
range navigation is disabled while a request is in flight. A different range starts with collapsed cards.

## `PrintPage`

Print-ready label sheet generator at `/print`. Takes a batch of labels from one of two sources and renders a grid of
barcode/datamatrix labels:

- **`?from=storage`** — the `PrintItem[]` JSON that `openPrintPage` wrote to `sessionStorage` under
  `print-page-items`. This is the normal path: a large batch in the query string would overflow the server's
  request-line limit (8 KB in Kestrel). `window.open` copies the opener's `sessionStorage` into the new tab, so the
  key is fixed — two batches opened one after another each keep their own copy, and a reload of the print tab
  still finds its labels. Stored entries are validated the same way as URL ones; bad entries are dropped.
- **`?item=TYPE:VALUE|LABEL`** (repeatable) — hand-written URLs, and the fallback `openPrintPage` uses when
  `sessionStorage` throws.

Supported types: `DataMatrix`, `EAN13`, `Code128`, `QR`. Uses `bwip-js` for canvas rendering.

Query param format: `TYPE:VALUE` or `TYPE:VALUE|LABEL` — pipe separates value from an optional human-readable
label shown above the barcode. The value may contain colons (e.g. URLs).

`?layout=text` switches every label on the sheet from `BarcodeLabel` to `TextLabel`. The first line of `LABEL`
(lines split on `\n`) is the bold title; the remaining lines form the subtitle below it. The code is a square
floated into the bottom-right corner (a zero-width float above it pushes it down), sized to 35% of the shorter
side of the label's inner area (minus `labelPaddingMm`); both texts wrap around it. A float rules out
`line-clamp`, so a `useLayoutEffect` measures the rendered label and binary-searches the longest title prefix
that, with an ellipsis, still lets the subtitle fit — a long name is cut before the subtitle is. The subtitle is
cut only when it does not fit on its own; the title is then a bare ellipsis. Overflow is checked with a 1 px
tolerance for sub-pixel rounding of mm-sized boxes, and the measurement reruns whenever a web font finishes
loading (`document.fonts` `loadingdone`, plus `ready` when fonts are still loading at mount), since the first
pass usually runs on the fallback font.
Without `LABEL` the title is the value itself. `openPrintPage(items, "text")` sets the param.

Both label kinds render their canvas with `image-rendering: pixelated`, so code modules stay sharp when the
canvas is scaled down to millimetres.

Items are loaded once into local state on mount; the list is **not** reactive to subsequent URL or storage
changes. This allows removing individual labels before printing without navigating away. Each label card has a
floating **×** `IconButton` that removes it, hidden via `@media print`.

Print layout is controlled by `PrintSettings` (also hidden on print):
- **Preset selector** — built-in presets (Термо 58×40, Термо 120×75, A4 4×7, A4 2×5, A5 2×4) plus user-saved custom presets in
  `localStorage` under `print-page-presets`; the last selected preset is restored from `print-page-last-preset`.
- **Manual fields** — label width/height (mm), columns, gap, page padding, label padding. All use `NumField` —
  the input can be cleared while focused and only snaps to the minimum on blur.

`@page { margin: 0 }` is injected globally via `GlobalStyles` so browser default print margins are removed and
`pagePaddingMm` (CSS `padding` on the page container) is the sole source of page margins. `labelPaddingMm` adds
inner padding to each `BarcodeLabel` in both preview and print. For 1D barcodes the bwip-js bar height is
calculated from the **unpadded** label height so the rendered canvas resolution stays fixed as padding changes —
only the CSS `maxHeight` constraint shrinks.

To open the print page programmatically use `openPrintPage(items)` from `@/utils/printUtils`.

Example URL: `/print?item=DataMatrix:ABC123|Товар А&item=EAN13:5901234123457&item=Code128:HELLO&item=QR:test`

Every `/print/*` page — `PrintPage` and each `PrintTablePage` sheet — calls `useForcedLightScheme()` so its
preview matches the paper. The hook sets `data-mui-color-scheme="light"` on `<html>` (the attribute MUI's
`colorSchemeSelector` drives), keeps it there with a `MutationObserver` whenever MUI rewrites it (on mount and
on every change of its `colorScheme`), and puts the user's resolved scheme back on unmount. `setMode` is not
called, so the saved preference stays as it was; portalled dialogs and menus turn light too, since the
attribute sits on the root. A new print route calls the hook as well. The inline script in `index.html` already
stamps `light` on these paths before React loads (see [Pre-mount paint](theme.md#pre-mount-paint)), and
`ThemeColorMeta` keeps the status bar light there (see [Browser theme color](theme.md#browser-theme-color)).

## Paper sheets — `PrintTablePage`

A paper sheet filled in by hand is a route under `/print/*` that loads its own data and hands it to
`PrintTablePage` from `@/components/print/PrintTablePage`: a title plus one table. The page describes its
`columns` (`header`, optional `width` and `align`) and builds `sheet = {title, rows}` once the query has data,
where each row is `{key, cells}` in column order. The component owns everything else — the loading spinner, the
error alert (`errorMessage` is the fallback when the error carries no text), the leading **№** column, `blankRows`
empty rows at the end for positions found beyond the list, and a single `window.print()` as soon as `sheet` first
arrives.

Print styles: `@page` is A4 portrait with 10 mm margins, `thead` repeats on every sheet, rows never split across
pages. Colours are fixed black on white so a dark theme does not leak into the printout.

Each sheet has an `open…PrintPage` helper in `@/utils/printUtils` that opens it in a new tab.

A sheet whose second column is a system quantity (receipt «План», stocktake «Учёт») can be printed without it
for a blind count. The print button opens `PrintQuantityMenu` from `@/components/print/PrintQuantityMenu` —
«С колонкой …» / «Без колонки …» — and the helper takes `withQuantity`; `false` adds `?quantity=0`, which the
page reads with `readPrintWithQuantity(searchParams)` and then drops that column, leaving
**Наименование / Факт**. The menu stops click propagation, so it is safe inside an `AccordionSummary`.

## `StocktakeNodePrintPage`

Count sheet for one stocktake cell at `/print/stocktakes/:id/nodes/:nodeId`. Data comes from the same
`GET /api/stocktakes/{id}/nodes/{nodeId}/stock` query as the counting accordion, so it reflects live stock, not
the saved count. Title is the cell path; columns are **Наименование / Учёт / Факт**, with standard goods and
serial units (name + inventory number, «Учёт» = 1) interleaved by `compareDraftRows`, so the sheet lists
positions in the same order as the counting accordion, then five blank rows.

## `ReceiptPrintPage`

Acceptance sheet for one receipt at `/print/receipts/:id`, opened by **Печать** in the header of
`ReceiptItemsSection` whenever the receipt has items. Data comes from `GET /api/receipts/{id}`. Title is the
receipt number, its name when set, and the warehouse; columns are **Наименование / План / Факт**, one row per
receipt item in receipt order with `plannedCount` as «План», then five blank rows. `openReceiptPrintPage(id,
withQuantity, itemIds)` limits the sheet to the selected items: the ids travel through sessionStorage (`?from=storage`) like
`openPrintPage`'s labels, with `?item=` params as the fallback, and `readReceiptPrintItemIds` reads them back.

### Barcode payload format

Barcodes printed for app entities carry an entity tag so a scanner can tell what was scanned. Built with
`formatEntityBarcode(entity, id)` from `@/utils/barcodeUtils` and read back with `parseEntityBarcode(raw)` →
`{entity, id} | null`.

Format: `pw:<entityCode>:<guid>` — `storagePlaceNode` → `spn`, `catalogItem` → `ci`, `organization` → `org`.

Parsing is strict: an untagged bare GUID is **not** accepted.
