# Движения, прогноз, каталог и структура склада

[Фронтенд](README.md)

## `StockMovementsPage`

Pivot table of stock movements at `/storage/stock-movements`. Filter state lives in URL params via
`useStockMovementsFilters` (`?items=` comma-separated catalog item ids, `?from=`, `?to=`, `?warehouse=`,
`?place=`, `?node=`, `?user=`, plus the display params `?preset=` and `?full=1`); ids are
resolved back into DTOs by `hooks/useCatalogItemsByIds`. `preset` and `full` stay out of the `filter` object, so
switching a preset or expanding the table does not change the pivot query key.

**Columns are groups.** Each catalog item spans one sub-column per metric of the active preset, then two
fixed ones: «Итого движение» (the raw net) and «Остаток». The first group is «Итого» — the sum of the
selected positions, computed server-side by summing the same columns, so it always adds up to what is on
screen. Metric labels are set vertically (`writing-mode: vertical-rl` plus a 180° rotation), which is what
fixes `METRIC_ROW_HEIGHT`. `stickyHeader` pins every `th` at `top: 0`, so the second header row carries an
explicit `top` — the height of the first row, measured with a `ResizeObserver` rather than assumed. The group
row holds a name over an article and `height` on a `th` is only a minimum, so a hardcoded offset parks the
metric row over the group row and the column borders visibly merge as soon as the table scrolls. A thick left
border opens a group, a thin one separates metrics inside it.

**Column widths are fixed.** The table runs `table-layout: fixed` over a `<colgroup>` of `DATE_COLUMN_WIDTH`
plus `VALUE_COLUMN_WIDTH` per sub-column. The automatic layout would size each column to the rows the
virtualizer happens to have mounted, and the widths would jump while scrolling; a value too wide for its
column is cut with an ellipsis instead.

**Column hover.** Every value and metric-header cell carries `data-col` — its flat sub-column index — and the
hovered column is tinted through a `<style>` element the table writes into directly, a `background-image`
gradient at 60% of `action.hover` layered over whatever background the cell already has. It is not React
state: a re-render per hovered cell would re-render every mounted cell of a table that can be thousands of
columns wide.

**Cell drill-down.** Clicking a body cell opens `StockMovementCellDialog` (local state + `useBackClosable`)
with the raw movements behind it, from `POST /api/statistics/stock-movements/cell`: the cell's day and item
(every selected item for the «Итого» group), and the metric's predicate for a metric sub-column, none for
«Итого движение» and «Остаток». The server collapses a burst — more than 10 movements by one user with one
action and direction, each within 5 minutes of the previous — into one expandable row, the shape a batch
assembly of FBS orders leaves. The list loads as an infinite scroll over a `before` cursor; the server ends
each page on a pause longer than that gap, so a group stays on one page — unless the activity ran for 4
hours without such a pause, where the page is cut regardless and the burst there may split. Clicking «Итого
движение» or «Остаток» lists the day's movements under the title «Движения за день»; the balance itself is a
running total that no list of one day's rows can explain. The pivot nets a
same-day cancellation against the move it reverses; the server pairs the listed rows the same way, matching
unit by unit each cancellation, earliest first, against the moves made before it, latest first — whatever
the pivot's coarser rule nets beyond those chronological pairs is matched regardless of order, so the
totals agree — and reports per row how much of it
is netted (`nettedQuantity` — the «взаимозачтено» / «взаимозачтено 1 из 2» chip). A half of a pair the cell's
metric leaves out comes as a `counterpart` of exactly one listed row — the partner it shares the most
quantity with — and renders greyed under it behind a `├─` / `└─` connector, so it appears once however many
rows it was matched against or pages they span. A half the metric does cover is a row of the list in its own
right and is never repeated as a counterpart. Times are
shown in the pivot's `timeZoneId`, the zone the day was cut in. Document links navigate with `replace`, as
every link inside a `useBackClosable` overlay must.

**Metrics** are named filters — an action set, a direction set and a receipt-tag set, ANDed, all optional.
The value is a signed net, so a metric restricted to `out` reports `−45` without the client deciding a sign.
Metrics may overlap («Новый товар» covers «Приёмка HOT»), which is why the net and balance columns come from
raw directions and the sub-columns are never summed to produce them.

**Presets** (`useStockMovementPresets`) are server-side and shared by everyone who can view the report; the
list query is invalidated after every write. The active one is `?preset=`, else the one flagged default, else
the first — the report has no columns without a preset, so there is no unselected state. `MetricsEditorDrawer`
edits a **draft** held on the page and passed straight into the pivot request: the preset is shared, and
saving merely to preview a metric would change the table for the whole team. The draft holds the name as well
as the metrics, so renaming is the same unsaved edit as adding a column; the chip keeps showing the stored
name until it is saved. The draft carries the id of the preset it was made against, so switching presets
discards it during render rather than through an effect, and selecting another preset clears it outright.
Saving sends the `version` the edit started from — the server requires it on every update — and a 409 means
someone else got there first.

Two details keep the live preview usable. A metric's **name is not part of the pivot query key** and a blank
one is sent as a `#n` placeholder: the name is a column label that changes no figure, so keying on it would
re-POST the whole pivot per keystroke, and an empty one would fail the server's `[Required]` and replace the
table with an error mid-rename. And each drafted metric carries a client-side `key` (`metricDraft.ts`) —
the API identifies a metric by position, which is also what dragging changes, so keying rows by index leaves
a focused input attached to whichever metric lands in that slot.

**«Итого за период»** renders only when `from` is set. Without it the table is in infinite mode, walking
backwards in 30-day windows, and a total over "however far the user happened to scroll" names no period.

**Full-tab mode** (`?full=1`) is a `<Dialog fullScreen>` holding the same table instance, with the preset bar
and a close button above it; `Escape` and the focus trap come from the Dialog. It deliberately does **not**
use `useBackClosable`: that hook marks a pushed history entry, and syncing `full` to the query string
replaces the entry and wipes the marker, so Back would reopen what was just closed. The table takes `fill`
there and stretches instead of capping at `70vh`. The «Метрики» button is hidden while expanded — the editor
is a `Drawer` and would render underneath the dialog.

**Catalog item selector** — `CatalogItemsSelect` restricted to `STOCK_MOVEMENT_ITEM_TYPES` (`standard` + `unit`;
groups, variations and bundles never hold stock). The selected items are what the pivot columns are made of, so
the clear icon is disabled.

**«По тегу» button** — opens `AddItemsByTagDialog`: pick one or more tags (`CatalogTagsFilter`), the dialog
queries `GET /api/catalog/for-select` with `tagIds` + `excludedTagIds` + `types` + `take=200`, previews the match
count and appends
the found ids to the current selection (duplicates skipped). It's a one-shot action — the tag itself is not
persisted in the URL. Excluded tags only narrow the picked ones: with no included tag the query does not run,
since exclusion alone would match most of the catalog. A warning is shown when the result hits the 200-item cap.

**Document tags are per metric, not global.** Each metric row of `MetricsEditorDrawer` holds one
`DocumentTagsFilter` per document type (`DOCUMENT_TAG_FILTERS`: приёмка, заказ, списание, инвентаризация): a
movement matches when the document of that type it came from carries any of the picked tags, so a non-empty
selection also excludes every movement made by another document or none. That is a column-shaping decision —
«сколько приняли с тегом HOT» next to «сколько ушло в заказы с тегом Акция» — and as one bar-level filter it could
only ever answer it for the whole table at once. Each tag list comes from its module's `GET /api/{module}/tags`,
gated by that module's view permission, so a picker is rendered only for a user holding it, the way the employee
filter is gated on `users.view`. The pivot query key lists every predicate field explicitly — a new metric field
that is left out of `predicates` in `useStockMovementsPivot` leaves the table stale when it changes.

The applied time zone sits in the tooltip of an `InfoOutlinedIcon` beside the page title («Сутки считаются по
часовому поясу Europe/Moscow»). It comes from `timeZoneId` on the pivot response and is not necessarily the
one the client sent: a warehouse with its own zone outranks the caller's, so the figures would otherwise
shift for a viewer elsewhere with nothing on screen to explain it. The icon stays rendered while the pivot
reloads — a caption that came and went with every request moved the whole page under the cursor.

## `StockForecastPage`

«Прогноз остатков» at `/storage/forecast`, requires `statistics.view` or `statistics.view_assigned` (the
endpoint additionally judges warehouse access itself). A paginated table of how long the stock of one
warehouse lasts; the warehouse is mandatory and lives in `?warehouse=`, the rest of the state in
`?search=`, `?types=`, `?tags=`, `?archived=`, `?warnings=`, `?sortBy=`, `?sortOrder=`, `?page=`,
`?pageSize=` through `useSyncedWithQueryState` / `useDebouncedSyncedWithQueryState` / `usePaginatedParams`.
The table itself is `ForecastBasePage`; `WarehouseForecastPage`
(`/storage/warehouses/:id/forecast`, reached from the «Прогноз остатков» button of `WarehouseViewPage`) is the
second wrapper around it and drops the warehouse filter, the way `WarehouseInventoryPage` does for «Остатки».
Columns, sorting, the settings dialogs and `StockForecastChip` are described in
[frontend-components.md](forecast.md#forecastbasepage).

## `CatalogPage`

Paginated, searchable catalog item list requiring `catalog.view` or `receipts.process_assigned`. Clicking a row
opens `CatalogItemDrawer`; the selected id lives in `?item=` (see the drawer-param convention in
[frontend-components.md](catalog.md#catalogitemdrawer)).

An empty type selection **disables the list query** — the server cannot express "no types match", so the page
renders the empty state locally.

Rows are selectable (`useSelectedItems` + `SelectionTableCell` + `BulkBar`) for everyone who sees the page:
«Этикетки» opens [`CatalogLabelsPrintDialog`](catalog.md#cataloglabelsprintdialog) for the selection,
and «Теги» — only with `catalog.edit` — is `useBulkTagsAction` with `kind: "catalog"` over
`POST /api/catalog/batch-update-tags`. The row keeps its own `onClick` that opens the drawer;
`SelectionTableCell` stops the click from reaching it. A delete from the drawer reports the ids it took
(`onDeleted` — the item plus a ProductGroup's children), and the page drops them from the selection with
`removeIds`.

## `ItemsBasePage` and the inventory-scope pages

`components/inventory/ItemsBasePage.tsx` is the whole inventory table: search, type/tag/archive filters,
pagination, drawers. It takes `warehouseId?`, `storagePlaceId?`, `nodeId?` as scope constraints, and the
warehouse filter `Select` is shown **only** when `warehouseId` is absent. The type filter is limited to
`PHYSICAL_CATALOG_ITEMS` (`standard` + `unit`).

The name cell is a `CatalogItemLink` that opens `CatalogItemDrawer` (it `stopPropagation()`s, so the row's own
click handler doesn't fire). Clicking a `unit` row opens `UnitItemsDrawer` — a bottom drawer paginating the
individual `UnitInventoryItem` instances of that catalog item inside the same scope; other types do nothing.
Both drawers use `useDrawerSearchParamsState` with the params `"catalogItem"` and `"unitCatalogItem"`.

Four pages are thin wrappers around it and differ only in which ids they forward and which names they fetch for
the breadcrumbs: `InventoryPage` (`/storage/inventory`, no ids — warehouse filter visible),
`WarehouseInventoryPage` (`/storage/warehouses/:id/inventory`, `warehouseId`), `StoragePlaceInventoryPage`
(`/storage/warehouses/:warehouseId/storage-places/:storagePlaceId/inventory`, + `storagePlaceId`) and
`NodeInventoryPage` (`.../nodes/:nodeId/inventory`, all three). All four require `warehouses.view` or
`warehouses.view_assigned`.

## `WarehouseViewPage` / `WarehouseEditPage`

`WarehouseViewPage` renders a pan/zoom Konva canvas of storage place rectangles (`WarehouseCanvas` from
`features/warehouse/`). Clicking a place opens `StoragePlaceDrawer` (`?storagePlace=`), a wide right drawer
holding a `StoragePlaceNodeTree`. Each leaf row has an inventory icon linking to that node's inventory page;
only leaves hold stock. Header icons open the place's inventory and print its labels.

**"Этикетки"** fetches `GET /api/warehouses/{id}/print` and calls `openPrintPage` with every node as a
`DataMatrix` label (value = `formatEntityBarcode("storagePlaceNode", node.id)`, label = the full path joined by
` / `). `StoragePlaceDrawer` has its own button printing only that place's nodes in the same format.

**"Редактировать ячейки"** below the tree toggles tree edit mode; **"Готово"** in the same position exits it.
The tree switches from
`StoragePlaceNodeTree` to `SortableNodeTree`, each row gains add-child / rename / delete actions and a drag
handle, and reorder calls `PUT .../nodes/reorder`. All operations update the nodes query cache in place from the
returned flat list.

`WarehouseEditPage` (`/storage/warehouses/:id/edit`) combines its **own** Konva canvas component — distinct
from the read-only variant in `features/warehouse/` — with a metadata form, driven by a MobX
`WarehouseEditStore` provided through context. It passes `isDirty: true` to `useEditLock` unconditionally,
because the canvas holds unsaved layout from the moment it opens.

`WarehousesPage` itself has **no permission guard** — it is reachable by any authenticated user; the server
scopes what is listed.
