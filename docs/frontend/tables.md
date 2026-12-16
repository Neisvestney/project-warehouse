# Таблицы, столбцы и строки

[Фронтенд](README.md)

## `DataTableContainer`

Standard list-page table shell: `Paper` → `LinearProgress` (while fetching) → `TableContainer` →
`TablePagination` with Russian labels baked in. Extends `PaperProps`. The `page` prop is **1-based**, matching
the `usePaginatedParams` convention; the component converts to MUI's 0-based value internally.

Changing the page size preserves the current page if it is in range, otherwise it selects the last page.
After fetching finishes, a page beyond the current total is also corrected through `onPageChange`.
An empty result uses page 1. While fetching, temporary totals do not change the stored page.

An `IntersectionObserver` watches the `TablePagination` wrapper. While it is off-screen and the result set spans
more than one page, a floating pill (`position: fixed`, bottom-right, `zIndex.fab`) fades in with prev/next
arrows and a `21–40 из 250` counter, so paging stays reachable from the middle of a long list. It hides again as
soon as the real pagination scrolls into view. `disableFloatingPagination` turns the pill off for a list that
does not want it.

On a first load (`isFetching` with `count === 0`) both the row and the pill swap their counters for `Skeleton`s,
instead of flashing a `0–0 из 0`. A background refetch keeps the previous totals on screen and only disables the
arrows, so an invalidation does not make the pagination blink.

## `TableColumnsButton` / `useTableColumns`

Use this pair for optional columns in any list table. `useTableColumns` accepts column descriptors with
`key`, `label` and optional `defaultHidden`, preserving additional fields such as `render` or `align` in its
result. Columns without `defaultHidden` are always visible; `false` makes a column optional and initially
visible, while `true` makes it optional and initially hidden.
`TableColumnsButton` is a controlled icon button with a «Настроить столбцы» tooltip and accessible label;
it renders nothing when its `columns` array is empty.

Recipe:

1. Declare descriptors outside the component, using unique, stable keys without commas. Mark opt-in columns
   with `defaultHidden: true`; use `false` for optional columns shown by default.
2. Call `useTableColumns(columns, {storageKey: "<list>.columns"})` in the list component. Choose a storage key
   specific to the list. For multiple tables on one page, also give each hook its own `queryParam` (default:
   `columns`). Keep the hook mounted for one list identity; remount it when changing that identity.
3. Put `TableColumnsButton` at the right edge of the summary above the table through `BulkBar.infoActions`
   (or `TableInfoBar.children` for a standalone summary), passing `optionalColumns`, `enabledColumns`
   and `setEnabledColumns` as `columns`, `value` and `onChange`.
4. Render headers and row cells from the same `visibleColumns` array, and include its length in loader,
   empty-row and footer `colSpan` calculations. With sortable optional columns, pass only visible descriptors
   to `useTableSort` so sorting falls back when a column is hidden.
5. Keep column selection outside filter reset, filter counts and pagination dependencies: it changes the
   view, not which records the API returns.

```tsx
import TableColumnsButton from "@/components/TableColumnsButton";
import {useTableColumns} from "@/hooks/useTableColumns";

const COLUMNS = [
  {key: "number", label: "Номер"},
  {key: "createdAt", label: "Создан", defaultHidden: true},
];

// Inside the list component:
const {visibleColumns, optionalColumns, enabledColumns, setEnabledColumns} = useTableColumns(
  COLUMNS,
  {storageKey: "receipts.columns"},
);

<TableColumnsButton
  columns={optionalColumns}
  value={enabledColumns}
  onChange={setEnabledColumns}
/>;
```

The URL stores enabled optional keys as a comma-separated string. Lists with initially visible optional
columns include `_configured` to distinguish an explicit selection from legacy selections that only contain
opt-in keys. Legacy selections retain initially visible columns; `_configured` alone hides every optional
column. Lists with only opt-in columns use an empty value to hide them all. Unknown keys are ignored.
`useSyncedWithQueryAndStorageState` supplies persistence:
the URL wins, while `localStorage` restores the selection on mount when the query param is absent. Browser
storage failure leaves URL state usable. Visible columns retain their descriptor order.

## `LinkTableRow`

A clickable list row that navigates to `to`. It is a `TableRow` with `hover`, `position: relative` and a
`react-router` `Link` stretched over the whole row (`position: absolute; inset: 0`), so the row behaves like a
real anchor: middle-click and Ctrl+click open a new tab, the context menu offers «Копировать ссылку», and
screen readers announce a link.

Safari does not treat a `position: relative` row as a containing block, so the row also carries
`transform: translate(0)` (makes it one) and `clip-path: inset(0)` (clips the overlay to the row). Anything inside
the row that overflows its box is therefore clipped, which is why the overlay's focus ring uses a negative
`outline-offset`.

The overlay is cloned **into the first cell**, not rendered as a direct child of the row: a bare `<a>` under
`<tr>` gets wrapped in an anonymous table cell and shifts every column one place. The first cell stays
unpositioned so the overlay resolves against the row.

`ariaLabel` is required — the overlay carries no visible text, so without it the row is an anonymous link.
Pass the row's identity (`Заказ 000123`, `Склад Основной`).

The overlay sits above the static cells, so any interactive cell content — an action button, a tooltip — must
be lifted out of its way with `position: relative; zIndex: 1` **on the element itself**, not on its `TableCell`
(a positioned cell would become the overlay's containing block and shrink it to that cell). A selection
checkbox goes through [`SelectionTableCell`](#selectiontablecell), which already does this:

```tsx
<LinkTableRow
  to={`/operations/orders/${order.id}`}
  ariaLabel={`Заказ ${formatOrderNumber(order.number)}`}
  selected={isSelected(order.id)}
>
  <SelectionTableCell
    checked={isSelected(order.id)}
    onCheck={(extendRange) => toggle(order, extendRange)}
  />
  <TableCell>{formatOrderNumber(order.number)}</TableCell>
</LinkTableRow>
```

Remaining props are forwarded to `TableRow`, and `sx` is merged with the component's own — list pages use it
for the `isFetching` dim (`opacity: isFetching && !isLoading ? 0.5 : 1`).

Used by the orders, receipts, stocktakes, writeoffs, marketplace accounts, employees and warehouses lists.

## `SelectionTableCell`

The checkbox column of a selectable table. The whole cell is the hit area, not just the checkbox glyph: its
content is a flex box stretched to the row height (`height: 1px` on the cell lets `height: 100%` resolve) and
raised above the `LinkTableRow` overlay, so a click anywhere in the column toggles the row instead of opening
it. The click is `stopPropagation`-ed too, so a row with its own `onClick` (the catalog list opens a drawer) does
not react to it. The cell itself stays unpositioned and renders its `children` ahead of the hit area, which keeps it usable
as the first cell that hosts the overlay.

`onCheck(extendRange)` receives `true` for Shift+click; pass it on to
[`useSelectedItems`](../frontend-state.md#useselecteditemsgetid-freshitems)' `toggle` to get range selection.
Shift+mousedown is `preventDefault`-ed so the range click does not also select the page text.

The header uses the same cell with `indeterminate` and the hook's `toggleAll`:

```tsx
<SelectionTableCell
  checked={allPageSelected}
  indeterminate={!allPageSelected && somePageSelected}
  onCheck={() => toggleAll()}
/>
```

Remaining props are forwarded to `TableCell`. Used by the orders, receipts, write-offs and stocktakes lists.

## `NotesTableCell`

A `TableCell` for the «Примечание» column. It renders the note as `body2` / `text.secondary`, truncated to
`maxWidth` (200px by default) with `noWrap`, and wraps it in a `Tooltip` carrying the full text. An empty or
missing note renders «—» and the tooltip stays disabled.

```tsx
<NotesTableCell notes={item.notes} />
<NotesTableCell notes={order.notes} sx={{position: "relative", zIndex: 1}} />
```

Remaining props are forwarded to `TableCell`, so a row inside `LinkTableRow` can raise the cell above the link
overlay to keep the tooltip hoverable.

Used by the orders list and the receipt, writeoff and stocktake item tables.
