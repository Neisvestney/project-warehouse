# Заказы маркетплейсов и сборка

[Фронтенд](README.md)

## `src/components/orders/marketplace/`

FBS-only pieces: `SyncOrdersButton` / `SyncOrdersDialog` / `SyncOrdersAccountAccordion` / `SkippedOrdersList`
(the import dialog and its per-account results), `useDownloadLabelsAction` / `DownloadLabelsDialog` /
`DownloadOrderLabelButton` / `LabelsErrorDialog` / `useDownloadLabels`, `MarketplaceOrderStatusChip`,
`MarketplaceOrderFilters` (shared by FBS and FBO, reads `/accounts/short` so a warehouse role without
`integrations.view` still gets the account picker; its optional `counts` takes the list meta's
`marketplaceTypeCounts`, `marketplaceAccountCounts` and `marketplaceStatusCounts` and puts an
[`OptionCount`](lists.md#optioncount) on each marketplace, account and posting status — «Все» options stay without one),
and `marketplaceOrderUtils` for the label and colour maps.

`SyncOrdersButton` and `SyncOrdersDialog` share the account picker, progress and per-account results for both
FBS header actions. The default mode imports orders; `statusesOnly` labels the action «Обновить статусы» and
starts `OrdersBackground` for each selected account, preserving successful starts if another account fails.
This mode also discovers orders and imports returns, but never confirms FBS drafts. Its picker warns about
unreadable credentials and running syncs; catalog and warehouse mappings do not gate this background pass.

`PostingNumberLabel` is the compact posting label for places with room for a single number, currently the
`OrdersAssemblyPage` summary. Once the posting has a `labelBarcode` it shows the barcode — what the assembler
scans off the label — as a `CopyableText`, and puts the posting number into an interactive tooltip as a second
`CopyableText`, so both stay copyable. Before packing there is no barcode yet, and the posting number itself is
shown and copied.

Marketplace supplies (`marketplaceOrder.supply`, Wildberries only) have three pieces. `MarketplaceSupplyLabel` is
the two-line cell — creation date and time on top, the name smaller below (the supply id when the name is empty),
the supply id in a tooltip; with `onFilter` it is a [`HoverActionLink`](shared.md#hoveractionlink) with a filter icon,
raised above the `LinkTableRow` overlay. `MarketplaceSupplySelect` is the filter picker: an `Autocomplete` over
`GET /api/orders/supplies`, newest first, searched on the server only by typed text (the label a pick writes into
the input does not search), narrowed to the account picked in `MarketplaceOrderFilters`, and it resolves an id from the URL through `GET /api/orders/supplies/{id}` — a 404 there clears the filter rather than leave an empty picker over an empty list.
`useSupplyFilterState` keeps the filter in the `supply` URL param. `OrdersListPage` with `supplyFilter` renders the
picker in its `FiltersBar` and sends `supplyId`; the FBS page's «Поставка» column calls the same hook, so a click
on a supply in a row sets the filter without the cell reaching into the list's state.

`MarketplaceOrderStatusChip` shows the posting's `returnState` in place of its status: «Частичный возврат»
(`warning`) or «Полный возврат» (`error`), with the marketplace status moved into the tooltip. A `cancelled`
posting always reads «Отменён» — the cancellation outranks any return on it. The return badge itself is
`MarketplaceOrderReturnChip`, which renders nothing for `none`. The order page passes `ignoreReturn` to the status
chip and puts `MarketplaceOrderReturnChip` beside it in the «Статус на площадке» row, so both are visible there.
`MarketplaceOrderReconstructedChip` — outlined «Из отчёта», nothing when `isReconstructed` is false — marks a posting
the history backfill rebuilt from the finance report; its tooltip warns that status and price are approximate. It
sits next to the status chip on the order page and in the FBO list's «Статус на площадке» column.
The order page also shows returns per line and per record: `OrderMarketplaceItemsSection` puts a «Возвращено» chip beside the quantity of every line with
`returnedQuantity > 0`, and `OrderMarketplaceReturnsDetails` adds a «Возвраты» row to `OrderMetaSection` whose
button expands every return record of the posting. Records with `isCountedAsReturn = false` stay in that list,
dimmed and marked «Не засчитан».

`OrderFinanceDialog` opens from «Финансы и история» beside the marketplace composition title on `OrderPage`.
The button and dialog require `analytics.view`. Its open state lives in the `finance` search parameter;
Back closes it, and `useRetainedValue` preserves the body through the exit transition. The money tab shows
order prices and `FinanceAccrualsSection`: signed journal rows, totals separated by currency, and links to
orders. The WB-only `OrderExemplarHistory` tab selects an exemplar and groups its known events by Moscow day,
with the current order highlighted and a separate total for the exemplar. On phones the dialog is fullscreen
and journal rows render as cards. Accrual category labels live in `features/marketplace/accrualCategories.ts`
and are shared with payout analytics.

`SyncOrdersDialog` picks accounts with `MarketplaceAccountPicker` and puts a warning icon at the end of a row
through `renderExtra` when the run will skip something for that account.

While the start request is in flight or any picked run is still `running`, `SyncOrdersDialog` shows an
indeterminate `LinearProgress` under the title. While the start request is in flight the dialog cannot be
closed at all, so its `onSuccess` never lands on a closed dialog; while a run is going, closing (backdrop,
Escape, «Закрыть») goes through `showConfirm` — the runs keep going on the server, only the live view is lost.
A failed runs fetch does not count as running. Back is blocked for that time
(`useBackClosable` with `blockBack`), because the popped history entry could not be restored if the user
chose to stay.

Once any run reports a skipped order with non-empty `offerIds` (a card problem, not a warehouse one),
`SyncOrdersDialog` puts a `warning` `Alert` at the top of the content telling the user to contact an
administrator to map the cards.

Labels are downloaded from two places and both need the same request, so the call lives in the
`useDownloadLabels` hook: it calls `ordersGetLabels` with `parseAs: "blob"`, unwraps the error via
`parseProblemFromBlob` and returns it as `{message, postingNumbers}`. Labels open for a look before printing:
the hook reserves a tab with `reserveBlobTab()` before the request — the click is still the current gesture
there — shows the PDF in it on success and closes it on any failure. The components stay markup.

Printing fills `LabelFileId`, and button availability depends on it, so after a successful download the hook
invalidates the order list and every printed order's card — otherwise the button would stay greyed out until a
manual refresh.

- `useDownloadLabelsAction` — the bulk action in the FBS list's selection toolbar. `getAction(orderIds)` returns
  the `BulkAction`; its click captures those ids and opens `DownloadLabelsDialog`, which `OrdersFbsPage` renders
  from the hook's `dialogs`. «Количество копий» defaults to one each time the dialog opens. The PDF puts
  all copies of each label page together in the selected sort order. The dialog also offers
  a «Группировать по» choice (`Не группировать` / `По артикулам` / `По магазинам, затем по артикулам`; the choice survives a reload in
  `localStorage` under `orders-labels-grouping`) and a «Перегенерировать этикетки» checkbox that maps to
  `forceRegenerate` — unlike the grouping it is **not** remembered and resets whenever the dialog closes, since
  a stuck flag would refetch every label from the marketplace on each print. A «Печатать название аккаунта»
  checkbox maps to `printAccountName`; it is not remembered either and follows the grouping — switching to
  `По магазинам, затем по артикулам` ticks it, any other grouping clears it, and the user can override it either
  way. On close it resets to that grouping default. «Печатать артикул» maps to `printArticle`, defaults to
  enabled and resets to enabled on close. It controls the WMS article overlay independently of the account
  name and grouping. An informational alert appears when the captured selection contains multiple marketplace
  types; downloading remains available. It sends **all** selected orders:
  the action _could_ know in advance whether an order has a stored label, but filtering the user's selection for
  them is not its job — the server's refusal comes back with a clear message.
- `useRebindOrdersAction` — the bulk «Обновить привязку» action in the FBS list's selection toolbar.
  `getAction(selectedOrders)` returns `null` when no selected order passes `isRebindable` (FBS, not external,
  `confirmed`), otherwise a `BulkAction` counting only those; the click opens a confirmation and the outcome —
  rebound, unchanged and refused orders — comes up in `RebindResultDialog`. The order page uses `isRebindable`
  for its own «Обновить привязку» button, painted `warning` while a line's snapshot differs from its card's
  mapping.
- `DownloadOrderLabelButton` — the button in the FBS order page header. It opens `DownloadLabelsDialog`
  and downloads the order's labels with the selected print options. It takes `MarketplaceOrderDetailsDto`, whose `parcels`
  carry the labels: the button is always visible but greys out when some parcel has no `labelFileId` and the
  status is not `awaitingDeliver`, with a tooltip explaining why.
- `LabelsErrorDialog` — the refusal is shown as a modal rather than a snackbar: both `marketplaceLabelNotReady`
  and `marketplaceOrderNotAwaitingDeliver` carry a list of postings in `args.postingNumbers`, and a list of
  thirty numbers does not fit a snackbar and times out before it can be read. The last error is held in state
  until the closing animation finishes, otherwise the modal empties in front of the user.

## `FulfillmentsDrawer`

Read-only right-hand drawer listing what was actually picked for one order position: source cell breadcrumb,
inventory number for `Unit`, chosen variant for `Variation`, an expanded component table for `Bundle`, plus who
assembled it and when. Opened from the order page's «Коробки и состав» and «Задания на сборку» cards, and from
the eye `IconButton` on every component row of `OrdersAssemblyPage`.

Every catalog item inside the drawer is a `CatalogItemLink` opening a nested `CatalogItemDrawer`, held in local
state (the drawer's own open state is local too, so the URL stays out of it): the card
headline uses the optional `catalogItemId` prop — the position's own item, which `AssemblyFulfillmentDto` does
not carry, so callers pass it down; the «Вариант: …» row uses `resolvedCatalogItemId`; bundle rows use each
component's `catalogItemId`. Without `catalogItemId` the headline renders as plain text.

Helpers in `components/orders/orderAssemblyUtils.ts`:

- `countFulfilledQty(fulfillments)` — progress count; a `Unit`/`Bundle` fulfillment always counts as 1.
- `getFulfillmentKind(fulfillment)` — `"unit" | "bundle" | "standard"`, so the three call sites don't each
  re-derive it.
- `collectBoxComponentFulfillments(order, orderBoxId, catalogItemId)` — fulfillments hang off
  `AssemblyTaskBoxComponent`, so an order box component's ones have to be gathered across every assembly task
  that took on that box.

## `OrdersAssemblyPage` accordions

Every order in the assembly list is one `AssemblyOrderAccordion`, whatever its task count — the top level is
always the order, so rows line up.

Orders start collapsed. An order with several tasks renders one `AssemblyTaskAccordion` per task, each with its
own summary: batch checkbox, status chip, positions progress. The order summary carries the tasks counter.

An order with exactly **one** task carries that task's status chip in its own `AccordionSummary` and shows
`fulfilled/total позиций` instead of the tasks counter. The task itself is rendered as
`<AssemblyTaskAccordion inline />`: with `inline` the component returns just the body — boxes, component rows,
«Начать»/«Завершить» — without an `Accordion` of its own.

Both accordions dim themselves while their order or task is being reread, through the `RefreshingAccordionHeading`
slot — see [frontend-realtime.md → Assembly screen](../frontend-realtime.md#assembly-screen).

Every order summary opens with a selection checkbox covering all tasks of that order: `checked` when they are all
selected, MUI's `indeterminate` when only some are. Toggling it calls `onTaskCheckChange` per task, so the page
keeps its flat `selectedTaskIds` set. Group headers and the «Выбрать все» row above the list do the same over
their groups' orders and over every visible order.

With nothing selected that bar shows the list summary instead: the number of orders on assembly and the
positions progress — `fulfilled из total` over `getTaskProgress` of every visible task, so the counters follow
the warehouse/search/tag filters. The assembly endpoint is not paginated, so both numbers are derived from the
loaded orders rather than from a server-side meta block.

Any task can be selected. The selection feeds a [`BulkBar`](lists.md#bulkbar) that counts selected orders and offers
«Собрать задания» and «Скачать этикетки». «Собрать задания» takes only the selected tasks for which
`getBatchDisabledReason(task, eligible)` in `batchEligibility.ts` returns an empty string, and needs
`canFulfill`. «Скачать этикетки» takes the marketplace orders among the selected ones. That reason is also the
tooltip of the per-task checkboxes. The selection outlives the filters, as on the other lists: a task hidden by
the warehouse/search/tag filter stays selected, and the selection counter and both actions include it; the bar
shows how many of the selected orders are hidden through its `hiddenCount`. They are
built from the whole loaded worklist, so a selected task that has since left the worklist drops out of them.
«Выбрать все» covers only the visible orders and leaves hidden selections untouched.

The order summary is split into two groups: a head (checkbox, order number link, progress caption pushed right
with `margin-left: auto`) and a chip row (order type, warehouse, marketplace account, the sole task's status,
posting number). From `md` up both groups are `display: contents`, so their children join the summary's own flex
row and it reads as a single line; `order: 1` on the progress and `order: 2` on the posting number keep those
two at the end of it. Below `md` the summary becomes a column of the two groups, and the chip row wraps.

## `OrdersAssemblyPage` grouping

The «Группировка» select in the filters bar splits the order accordions into groups; the value lives in the
`group` query param and is mirrored into `localStorage` under `ASSEMBLY_GROUPING_STORAGE_KEY` via
`useSyncedWithQueryAndStorageState`, so opening the page without the param restores the last chosen mode while a
shared link still wins. The tag filter is kept the same way under `ordersAssembly.tags`: the worklist is opened
many times a day with the same tag set. An empty filter is written as `tags=` instead of being dropped, so a
cleared filter stays cleared on the next visit. `groupAssemblyOrders(orders, grouping)` in `assemblyGrouping.ts` is
a pure client-side split of the already loaded list, so a new mode is one more `AssemblyGrouping` member plus a
`case` in `getGroupKey` returning `{key, label, rank}`. Groups sort by `rank`, then by label — `rank` pins fixed
orders (task status, order type, marketplace via `MARKETPLACE_TYPE_RANK`) and pushes catch-all groups («Без магазина», «Пустой состав») to the end.

- `status` uses the order's summary status: all tasks `done` → «Готово», all `pending` → «Ожидает», anything
  else → «В работе». Order status itself is always `Assembly` on this page, so it can't group anything.
- `composition` keys on the order boxes' catalog items with quantities summed across boxes, so orders group
  only when their whole content matches; the label lists `name ×qty`.

Each group is an `AssemblyOrderGroup`: a header with a chevron, label, order count and a batch checkbox over
every selectable task of the group (feeding the same `onTaskCheckChange` as the order checkboxes), and the order
accordions below it in a `Collapse` with `unmountOnExit`. Groups start collapsed; clicking anywhere on the header
except the checkbox toggles it. The expanded state is local to the group and keyed by `${grouping}:${key}`, so
switching the mode remounts every group collapsed. With `none` the orders render as a plain list with no group
wrapper.

## `components/marketplace/MarketplaceAccountChip`

The marketplace account chip: account name, colored by `MARKETPLACE_TYPE_COLORS`, linking to
`/marketplaces/{accountId}`. Takes `accountId` / `name` / `type` — the sources differ (an account
object, a flattened `MarketplaceOrderDto`) — plus an optional `search` for the link's query string
(`?tab=warehouses`, `?tab=cards&item=…`), and passes the remaining `ChipProps` through. The click
`stopPropagation()`s, so it stays safe inside accordion summaries and clickable rows.

Call sites: `OrderMetaSection` («Магазин»), the `OrdersAssemblyPage` order row, `CatalogItemDrawer`
(«Привязан к карточкам») and `WarehouseViewPage` («Привязано к складам маркетплейсов»).

## `components/marketplace/MarketplaceAccountPicker`

Checkbox list of marketplace accounts with «Все Ozon» / «Все Wildberries» / «Все Яндекс Маркет» shortcuts (shown only for types
present in the list). Generic over any `{id, name, type}` row; the selection is a controlled `Set<string>`
(`selected` / `onChange`). `renderExtra(account)` puts per-row content at the end of the row, such as a warning
icon. Used by `SyncOrdersDialog` and `AutoMapCardsDialog`.
