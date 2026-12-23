# Фильтры, вкладки, массовые действия и сводки

[Фронтенд](README.md)

## `FiltersBar`

Слот `chips` выводит активные условия отдельной строкой внутри рамки. На телефоне эта строка
остаётся видимой при свёрнутых фильтрах. Если условий нет, передавайте пустое значение.

Filter row rendered as an outlined card — rounded border in `divider`, a faint `primary` tint background and
`px: 2 / py: 1.5` padding — so the filters read as a block separate from the table below.

The leading label is a `FilterAltIcon` on a rounded square plus a «Фильтры» caption. Controls go in
`children`; the optional `actions` slot renders at the right edge (`ml: "auto"`) for things like a rarely used
toggle. `activeCount` is the number of filters that differ from their defaults; the page computes it, since only
the page knows what its defaults are. The desktop row does not show it as a number: the controls are visible
there, and a count next to the caption would shift them whenever it appears.

The icon reflects `activeCount`: grey on a neutral square while it is zero, `primary` on a `primary`-tinted square
once a filter is on. With `onReset` passed, the icon is a button («Сбросить фильтры»): while filters are active,
hover or keyboard focus (with a focus ripple) turns it into a cross, and a click calls `onReset`. The two icons
are stacked and cross-fade with a quarter turn, and the colours fade between the grey and `primary` states; all of
it is off under `prefers-reduced-motion`. On touch screens
(`hover: none`) the cross shows for as long as filters are active. With no filters on, the button is
`aria-disabled`, out of the tab order and without a ripple rather than `disabled` or swapped for a plain icon, so
keyboard focus stays on it after a reset. A `::before` overlay widens its hit area by 4px on each side for touch
without affecting the layout. `onReset` puts back the default of every control the bar holds —
the same set `activeCount` counts — and nothing outside it: the header search, `StatusTabs`, the sort and display
options such as a grouping stay. A value that is required rather than a filter (the item list of stock movements)
is not counted and not reset. Every page with a `FiltersBar` passes `onReset`; the setters write through
`SearchParamsProvider`, so the whole reset lands in one navigation.

Below `sm` the bar collapses into a single row — the icon, the label with the `activeCount` chip after the caption
and a chevron (one toggle button; the icon stays outside it, as a button cannot nest in another).
The `actions` stay visible beside the toggle when they fit; otherwise they wrap below it.
Actions also wrap within their group, with spacing between them and each action limited to the bar's content width.
The controls open under the header on tap, stacked, each at full width. The widths a page sets on its controls for the desktop row
(`flexBasis`, `minWidth`, `maxWidth`) are overridden there, so a page never needs its own mobile layout for the
bar. The collapsed row is why `activeCount` matters: without it a phone user cannot tell a filter is on. An
`alignItems` passed through `sx` is meant for the desktop row; the collapsed column always stretches its content.

Every `Button` and `ToggleButton` inside the bar (controls and `actions` alike) is 40px high on desktop, the height of
`size="small"` inputs — MUI's `size="small"` buttons are shorter. Below `sm` this is a minimum height,
so wrapped labels fit inside the buttons. Pages do not set button heights themselves.

The `sx` prop is **merged** with the component's own defaults via MUI's array `sx` syntax, not replaced.

## `StatusTabs`

The status filter of a document list (orders, receipts, write-offs, stocktakes) is a row of tabs above the
`FiltersBar`, not a select inside it: «Все» plus one tab per status, each with a count badge. The page passes
`statuses` (tab order), `labels` and `counts` — the endpoint's `meta.statusCounts`, which ignores the status filter
and honours every other one, so a tab shows how many documents the list would hold if picked; «Все» is their
sum, and a zero badge is greyed out. The value lives in the `status` URL param, `""` standing for «Все».
Optional `leadingTabs` adds aggregate tabs before «Все», each with its own value, label and count. Their
counts are separate from `counts`, so the «Все» sum includes each document only once.

Pass the list query's `isFetching` as `loading`: while any request is in flight — a tab switch, a filter change,
a background refetch — every badge is covered by a skeleton, even when the counts come from cache. Wire `counts`
from [`useSettledValue(data, isFetching)`](../frontend-state.md#usesettledvaluetvalue-fetching): only a settled
response reaches the badge, while the cached entry a key change serves at once stays out of it. The badge goes
through [`SkeletonFade`](#skeletonfade), which keeps the settled badge laid out under the skeleton, so the tabs
keep their width through the request. Before the first response there is nothing to retain, so each badge is a
skeleton of the badge's own size. The tabs are `scrollable`, which keeps five or six statuses usable on a phone.

## `BulkBar`

Dense toolbar shown above a table while rows are selected: a `primary.main` band with the selected count on the
left, a clear button pinned next to it, and the bulk actions at the right edge. The selection band sticks
to the top of the viewport while scrolling, above table content and below the navigation sidebar.

`count` is rendered through `pluralCount`, so `countLabel` takes the three Russian forms of the phrase
(`{one: "заказ выбран", few: "заказа выбрано", many: "заказов выбрано"}`). `hiddenCount` — the part of `count`
the current filters hide — adds «(скрыто: N)» after it, with a tooltip saying the actions reach those rows too;
zero or omitted shows nothing. `onClear` drops the whole selection —
pair it with [`useSelectedItems`](../frontend-state.md#useselecteditemsgetid-freshitems)'s `clear`.

Actions arrive as data, `actions: BulkAction[]` — `{key, label, icon?, count?, onClick, pending?, disabled?,
primary?, danger?}` — and the bar owns their markup. `onClick` receives the originating mouse event so an action
can capture its screen position before the dropdown closes. `primary` actions always become desktop toolbar buttons.
Other actions become buttons in their declared order while the row has enough room; the rest go under «Ещё».
The bar reserves the larger of the selection label width and the full compact summary width, then measures
buttons, gaps and dropdown, requiring 48 px of spare width to promote an
action and 16 px to retain it. This hysteresis absorbs small changes in counter widths near the boundary.
Below `sm` every action goes into a single «Действия» dropdown. A dropdown that would hold a
single action with no button beside it is dropped and that action becomes a button, red when it is `danger`. `count` is appended to the
label as `(N)`, `pending` swaps the icon for a spinner (the dropdown button spins while any of its items is
pending and is disabled only when all of them are), `danger` paints the menu item and toolbar button red. With nothing selected
the bar falls back to the list summary — `info: TableInfoStat[]` rendered as a [`TableInfoBar`](#tableinfobar),
`infoLoading` while the list is fetching — and renders nothing if `info` is omitted too. The fallback keys off
`count`, not `actions`: a selection that happens to offer no action keeps the selection band with its clear
button rather than silently turning into the list summary. So a caller builds the action list only while
something is selected and never needs a separate visibility flag.

Disabled toolbar buttons use an opaque theme surface with secondary text so their labels and pending spinners
remain legible against the selection band in both color schemes.

`infoActions` holds display controls such as `TableColumnsButton` at the right edge of the summary through
`TableInfoBar.children`. These controls are hidden while rows are selected. The summary appears below the
selected count, with smaller `caption` text. Summary stats wrap as whole «label value» pairs within the left
section. Action buttons align vertically with the center of this section and wrap when the controls do not
fit the available width.
Both toolbar variants share a CSS grid cell, which reserves the larger height in either
state so selecting or clearing rows does not move the table. The inactive variant stays laid out with
`visibility: hidden`, `inert` and `aria-hidden`; resizing and summary changes update the reserved height naturally.

An action that needs its own dialog stays data too: a hook returns `{getAction, dialogs}`, the page puts
`getAction(...)` into the list and renders `dialogs` next to the table (see `useDownloadLabelsAction`).

## `useDocumentBulkTransitions`

Status transitions of a document list's selection, for modules whose backend exposes
`POST /{module}/batch-transition` (receipts, write-offs, stocktakes). Returns `{actions, dialogs, alerts}`:
`actions` go into the `BulkBar` list, `dialogs` is the `ConfirmDialog` of the transition being confirmed, `alerts`
lists the documents the backend refused, one line per document with its error.

The transitions come as data — `DocumentBulkTransition<TStatus, TTransition>[]` in a
`components/{module}/{module}BulkTransitions.tsx` file: `{transition, from, label, failedVerb, icon, primary?,
danger?, confirm?}`. An action appears only while the selection holds a document in one of its `from` statuses and
sends only those; `confirm` asks first. `enabled` is the page's edit permission; `onTransitioned` gets the ids
that went through — pass `useSelectedItems`' `removeIds`. The orders list keeps its own transitions
(`orderBulkTransitions.tsx`), since its endpoint takes a target status rather than a transition name.

## `OptionCount`

The count of a filter option, pushed to the trailing edge of a `MenuItem` or an Autocomplete option by
`ml: "auto"` — both are flex rows. A zero is `text.disabled`, like a zero [`StatusTabs`](#statustabs) badge, and
`undefined` renders nothing, so a select shows bare options until the first response. The counts come from the
list's `meta`, computed the same way as `statusCounts`: each picker's counts ignore its own filter and honour
every other one. A `Select` whose items carry a count needs a `renderValue`, otherwise the closed field shows
the number too.

Wire the counts the way [`StatusTabs`](#statustabs) wires its badges: the meta through one
`useSettledValue(data, isFetching)`, and the list query's `isFetching` as `loading`. While any request is in flight
the retained number sits under a [`SkeletonFade`](#skeletonfade), so a menu opened mid-refetch neither jumps nor
passes the previous filters' numbers off as current. `WarehousesSelect` and `MarketplaceOrderFilters` take it as
`countsLoading`.

## `SkeletonFade`

Crossfades a skeleton over a value that is being refetched: `loading` fades the content out and a skeleton of the
content's exact box in, and back when the request settles. Mounted while already loading, it shows the skeleton
at once — a menu opened mid-refetch gets no blank gap. The content stays laid out the whole time, so the
surrounding row never changes width, and is `aria-hidden` while covered, so a screen reader skips the stale value. Use it for a small retained value — a count badge, an option count, a list stat — that is
replaced in place; a first load with nothing to retain renders a sized `Skeleton` of its own instead. The fade
sits on a wrapper around the `Skeleton`, because the pulse animation drives the skeleton's own `opacity`.

## `TableInfoBar`

Dense toolbar with the summary of a whole list, sitting above a table. Its default height matches the
selection toolbar in [`BulkBar`](#bulkbar). It is outlined rather than filled — a
`divider` border around `text.secondary` labels on the bare surface — so the summary stays quieter than both
the table and the `primary.main` selection band. `compact` uses `caption` text in a row at least 20 px tall with inherited
text color at 70% opacity and no border or padding. A 4 px negative top margin keeps it close to the selected
count. Stats wrap as whole pairs when needed to fit inside the selection band.

`stats: TableInfoStat[]` — `{key, label, value, color?, hidden?, onClick?, active?}` — is rendered as a row of
«label value» pairs with the value in bold; `color` tints it (`error.main` for a counter that signals trouble) and
`hidden` drops a stat that carries no meaning, such as a zero counter. On a phone the stats wrap onto new lines
as whole «label value» pairs — a label never breaks in two — and the bar grows taller instead of overflowing. A stat with `onClick` becomes a toggle
that narrows the list to what it counts: `active` outlines it in its own `color` and sets `aria-pressed`. Keep an
active stat visible even when its count drops to zero, or the user loses the way to switch it off. `loading` covers every value with a
[`SkeletonFade`](#skeletonfade), and `children` are pushed to the right edge.

The numbers describe the whole filtered set, not the current page, so they come from the endpoint's
`PaginatedWithMeta` envelope (see [backend-patterns.md](../backend-patterns.md#paginatedwithmetat-tmeta)) rather
than from `items`. A page normally passes the list through `BulkBar`'s `info` prop instead of mounting this
component itself.

Wire it the way [`StatusTabs`](#statustabs) wires its badges: build `stats` from
[`useSettledValue(data, isFetching)`](../frontend-state.md#usesettledvaluetvalue-fetching) and pass the list query's
`isFetching` as `loading` (`infoLoading` on `BulkBar`). A `hidden` condition reads the same settled data and
keeps the stat visible only while the first request is still in flight
(`hidden: (!!meta || !isFetching) && !meta?.overdueAssemblyCount && …`): on the first load every stat waits under
a skeleton and only then drops out instead of popping in, while a disabled or failed query with no data hides it.

## `SearchInput`, `SelectAllHeader`, `InfoRow`, `TableRowLoader`, `TableRowEmpty`, `PageGenericHeader`

Thin presentational wrappers; read the file. Two non-obvious details: `InfoRow`'s label column is fixed at
**160 px** from `sm` up (that is what keeps detail views aligned across pages), and `SelectAllHeader` swallows `mousedown`
and every `keydown` except `Escape`/`Tab`, so a dropdown stays open and its arrow-key navigation doesn't hijack
the «Выбрать все» / «Снять выбор» buttons.

`InfoRow`'s value slot renders as `Typography component="div"`, so a chip or any other block element can be
passed as `value` without invalid nesting.

`SearchInput` shows a clear button at the end of the field while it holds text; the button calls
`onChange("")`, so the caller's debounced URL sync handles it like any other edit.

Below `sm` `InfoRow` turns into a column: the label loses its fixed width, drops to `body2` size and sits above
the value, which then gets the full width of the container for long strings and chips.

`PageGenericHeader` has three slots besides `title`: `children` (the middle block — search, filters), `actions`
(action buttons) and `refresh`. The `refresh` slot is rendered twice with breakpoint-gated `display`: from `md`
up it is the first item of the actions group, below `md` — where the header stacks into a column — it moves into
the title row and is pushed to its right edge with `ml: "auto"`, so the reload action stays reachable without
adding a row on narrow screens.

The actions group is a wrapping row aligned to the right edge. Below `md` every direct child gets
`flex: 1 1 auto`, so buttons share the row evenly and a lone button spans the full width; `IconButton`s keep
`flex: 0 0 auto` to stay square. Pass buttons to `actions` as a fragment rather than a nested `Stack` — a
wrapper collapses into a single flex item and its buttons stop stretching.
