# Каталог и печать этикеток

[Фронтенд](README.md)

## Catalog

## `features/catalog/catalogItemTypes.ts`

The single source of truth for catalog item type metadata:

```ts
CATALOG_ITEM_TYPE_CONFIG: Record<CatalogItemType, {label: string; color: ChipProps["color"]}>
CATALOG_ITEM_TYPES: CatalogItemType[]      // all types, derived from the config keys
PHYSICAL_CATALOG_ITEMS: CatalogItemType[]  // ["standard", "unit"] — the only types that hold stock
```

`CATALOG_ITEM_TYPES` is derived from the config keys, so the two cannot drift. `PHYSICAL_CATALOG_ITEMS` is the
type set for anything stock-related — `ItemsBasePage`'s type filter and `StockMovementsPage` (both its
`CatalogItemsSelect` and the by-tag dialog) restrict themselves to it, since groups, variations and bundles
never hold inventory of their own.

**When a new type is added to the backend OpenAPI schema, update only this file** — `CatalogItemTypeChip`,
`CatalogTypesFilter` and the creation `Select` all follow automatically.

## `CatalogItemDrawer`

Reusable right-side drawer for viewing and editing any catalog item. Mount it on a page with
`useDrawerSearchParamsState`; inside a `useBackClosable` overlay drive it with `useDrawerLocalState` and pass
`backClosable` (see `FulfillmentsDrawer`). `onOpenItem` exists for in-drawer navigation (e.g. "open parent group").

Edit is hidden for items with a `groupId` — those are managed by the parent group, shown as an info alert.

The drawer sits on the dialogs' z-index layer (`zIndex.modal`), not on MUI's drawer layer below it, so a link
inside a dialog opens it on top. Among equal layers the modal mounted last is on top, which keeps the drawer's
own dialogs above it.

**Header actions** (both modes, and also for group-managed items):

- **Скопировать GUID** — copies the raw id via `copyToClipboard` (`utils/clipboardUtils.ts`:
  `navigator.clipboard` with a hidden-textarea + `execCommand` fallback for insecure origins and the Capacitor
  shell), then reports the result via snackbar.
- **Остатки** — a link to `/storage/inventory?item=<id>`, the stock page filtered to this one item. Shown only
  for physical types (`PHYSICAL_CATALOG_ITEMS`, the only ones that hold stock) and to holders of
  `warehouses.view` / `warehouses.view_assigned`, the gate of the inventory endpoint.
- **Печать этикетки** — opens [`CatalogLabelsPrintDialog`](#cataloglabelsprintdialog) with this one item.

## `CatalogLabelsPrintDialog`

Label printing for one or many catalog items (`components/catalog/CatalogLabelsPrintDialog.tsx`), used by the
drawer's **Печать этикетки**, the catalog list's «Этикетки» bulk action and the receipt items' **Этикетки** button
through `useCatalogLabelsPrintAction` (`{getAction(items), open(items), dialogs}`, the items captured on click). It takes
`CatalogLabelItem` — `id`, `fullName`, `article`, `barcode`, optional `count` — so both `CatalogItemDto` and the
list's summary rows fit. The user picks a kind and a copy count (1–200, «копий на позицию» for several items);
`openPrintPage` gets every item repeated that many times, in selection order.

Passing `countModeLabel` (to the dialog or the hook) adds a choice between that fixed count, the default, and
`item.count` copies per item under the given label; items with a zero count are skipped, and the dialog says how
many. **Печать** is disabled while the chosen options leave no label to print.

- _Внутренний код_ — `DataMatrix` with `pw:ci:<guid>` (see
  [barcode payload format](pages.md#barcode-payload-format)), caption `fullName · article`.
- _Название и артикул_ — the same internal `DataMatrix`, printed with the `text` layout of `PrintPage`:
  `fullName` as the title, `Арт. <article>` below it (omitted when the article is empty), both wrapping around
  the small code in the corner.
- _Штрихкод товара_ — the item's own `barcode`, caption `fullName · article`; encoded as `EAN13` for 12–13 digit
  values, otherwise `Code128`, since bwip-js rejects non-numeric EAN13 payloads. Disabled when no item has a
  barcode; items without one are skipped, and the dialog says how many.

**Convention:** wherever a catalog item name is rendered — table cell, card headline, drawer row — it should be
a `CatalogItemLink` that opens this drawer. When building a new page or drawer that shows catalog items, add the
open-drawer affordance as part of the initial implementation, not as a follow-up. Where the state lives depends
on whether the owner itself is addressable by URL:

- **Page, single link owner** → `useDrawerSearchParamsState("catalogItem")` plus a local `<CatalogItemDrawer>`.
  The opened item lands in the URL and stays deep-linkable (`ItemsBasePage`, `ReceiptItemsSection`,
  `WriteoffItemsSection`). `CatalogPage` is the one exception: it uses `"item"` for its own row drawer, a
  page-local param that must not be confused with the shared `"catalogItem"` name.
- **Page whose links live in components rendered in a loop** → wrap the page in `CatalogItemDrawerHost` and
  call `useOpenCatalogItem()` in the leaf. A per-component drawer would open N copies at once, since the state
  is shared via the URL.
- **Nested inside a drawer/dialog whose own open state is _not_ in the URL** → `useDrawerLocalState()`, with the
  nested `<CatalogItemDrawer>` rendered inside the parent. `FulfillmentsDrawer` is the reference case. A URL
  param here would survive a cold load and reopen the nested drawer on top of a closed parent. Never reuse
  `"catalogItem"` for this — that name must survive a cold load.

## `CatalogItemDrawerHost`

Renders exactly one `CatalogItemDrawer` for a whole page (param `"catalogItem"`) and publishes its open function
through context. The context and the `useOpenCatalogItem()` hook live in a separate `CatalogItemDrawerContext.ts`
so the host file only exports a component (react-refresh rule).

```tsx
// page
<CatalogItemDrawerHost>
  <Stack spacing={2}>…</Stack>
</CatalogItemDrawerHost>;

// any descendant, however deep
const openCatalogItem = useOpenCatalogItem();
<CatalogItemLink catalogItemId={c.catalogItemId} onOpen={openCatalogItem}>
  …
</CatalogItemLink>;
```

`useOpenCatalogItem()` **throws** outside the host — a missing wrapper fails loudly instead of silently doing
nothing. Used by `OrderPage` and `OrdersAssemblyPage`.

## `CatalogItemLink`

A `HoverActionLink` with `OpenInNewIcon`: click calls `onOpen(catalogItemId)`.

Content is passed as **children** because the composition differs per call site (chip before or after the name,
inventory number, archive icon, extra badges) — the wrapper stays flag-free.

```tsx
<CatalogItemLink
  catalogItemId={c.catalogItemId}
  onOpen={openCatalogItemDrawer}
  spacing={0.5}
>
  <Typography variant="body2">{c.catalogItemName}</Typography>
  <CatalogItemTypeChip type={c.catalogItemType} />
</CatalogItemLink>
```

## `CatalogItemTypeChip`

A `Chip` mapping `CatalogItemType` to a label and colour straight from `CATALOG_ITEM_TYPE_CONFIG`. Takes every
`ChipProps` except `label`/`color`.

## `CatalogTypesFilter` / `CatalogTagsFilter`

Shared filter controls used by `CatalogPage`, `ItemsBasePage` and `AddItemsByTagDialog`.

`CatalogTypesFilter` is a multiselect `Select` with a checkbox per type; `options` defaults to
`CATALOG_ITEM_TYPES`, inventory pages pass `PHYSICAL_CATALOG_ITEMS`. `renderValue` shows «Все» for the full set,
«Нет» for none, `"N типов"` for 2+, or the single label.

`CatalogTagsFilter` is `TagFilterAutocomplete` over the full catalog tag list (`GET /api/catalog/tags`, filtered
client-side); value and `onChange` are a `TagFilter`, see [Tag filters](marketplace.md#tag-filters-tagfilterautocomplete).

Both pin a `SelectAllHeader` above the options — injected as the `Select` menu's first child and via the
`Autocomplete` `paper` slot of `TagFilterAutocomplete`.

**URL state** — `useCatalogTypesFilter(key?, options?)` keeps the type selection in a query param. The full
`options` set is the default and is omitted from the URL; an empty selection is stored as `none`
(`NO_ITEM_TYPES`), because serializing it to `null` would drop the param and read back as "all types". The tag
condition lives in `?tags=` through `useTagFilterState`.

## `CatalogItemsSelect`

Autocomplete for catalog items, single or multi.

- **Single mode** — the value is an entity `id` (`string | null`); the optional `onDtoChange` callback fires
  with the resolved `CatalogItemSummaryDto`, so a caller needing `fullName` or `type` does not have to issue a
  second query.
- **Multi mode** — value and `onChange` work with `CatalogItemSummaryDto[]`.

Both debounce the search input (300 ms), fetch via `catalogGetForSelectOptions`, and **cache selected items so
they survive search changes** — otherwise a selected chip would vanish as soon as the user typed a query that
does not match it. `types?` is passed straight through to the endpoint as server-side filtering. Single mode
resolves its id through `useCatalogItemsByIds`, so an id nobody knows leaves the field empty instead of
raising an error.

## `SearchWithItemsInput`

Для дополнительных чипов страница передаёт `extraChips` с полями `id` и `label`. При удалении чипа `onExtraChipsChange` получает оставшиеся идентификаторы этой группы. Общая очистка сбрасывает обе группы и текст. На странице сборки так отображаются [отсканированные заказы](../domains/orders/assembly.md#поиск-сканером).

One field for free-text search and a set of catalog items, used in the page header where a list is searched by
text and filtered by «содержит позицию» at the same time (the lists of orders, receipts, write-offs and
stocktakes, the assembly page, the stock pages built on `ItemsBasePage`, the «Карточки» tab of a marketplace
account, where it sits in the `FiltersBar`). It is a
`multiple` + `freeSolo` `Autocomplete` whose value is the chosen items and whose input is the search text; the
caller keeps both in the URL as usual (`search` through plain `useSyncedWithQueryState`, `item` as a
comma-separated id list) and the endpoint gets `catalogItemIds` with OR semantics.

`text` / `onTextChange` carry the committed search text, not what is being typed: the field keeps the typed text
in its own `useDebouncedLocalState` and calls `onTextChange` after the debounce. Keystrokes re-render only the
field; the page re-renders only when the committed query changes. Picking an item and the clear button commit
the emptied text at once, together with the items, so the list reloads once. The caller passes `text` to the
endpoint as is, without debouncing it again.

While the field holds text, the dropdown opens with «Искать «…»» as the first, auto-highlighted option — Enter
or a click on it just closes the dropdown and keeps the text — followed by catalog items matching the same text.
Picking an item adds it as a square chip and clears the text, so the next query starts from scratch; typing
after the chips continues the text search. Backspace on an empty input removes the last chip, the clear button
drops both the chips and the text. The chips are resolved through `useCatalogItemsByIds`, so ids restored from a
link show up as names; an item picked in the dropdown is kept locally and shown at once, without waiting for that
lookup. The dropdown stays closed while the text is empty: with nothing typed there is nothing to
search and no catalog suggestion to make.
