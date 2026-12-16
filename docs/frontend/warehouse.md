# Склад и сканирование

[Фронтенд](README.md)

## Warehouse & scanning

## `WarehousesSelect`

Autocomplete over warehouses, single or multi, debounced (300 ms) on `warehousesGetForSelectOptions` (`GET /api/warehouses/for-select`, fuzzy, ordered by search relevance).

- **Single mode** — the value is a warehouse `id` (`string | null`), resolved through
  `warehousesGetByIdOptions` so an id outside the current search page still renders its name; `onDtoChange`
  reports the resolved `WarehouseSummaryDto` on load and on every change.
- **Multi mode** — value and `onChange` work with `WarehouseSummaryDto[]`, and selected warehouses are merged
  into the option list so a chip survives a search that does not match it.

`canAutoSelect` (single mode only) picks the sole warehouse for the caller: it fires **once**, and only while
the value is empty and the search box is untouched. The count comes from a separate unfiltered `pageSize: 1`
query the flag enables, not from the search query — a search narrowing the list to one result must not
silently change the value. That same query also turns the select `disableClearable` while exactly one
warehouse exists, so the caller does not have to count them itself; passing `disableClearable` explicitly
still wins. Both behaviours are gated on the flag itself, not just on the query's `enabled`: a disabled
query still serves data another select put in the cache, so a select without `canAutoSelect` never
auto-selects or locks the clear button.

`counts` (single mode) puts an [`OptionCount`](lists.md#optioncount) next to every option, keyed by warehouse id; a
warehouse missing from the map shows zero. Without it a caller's own `renderOption` passes through.

## `features/warehouse/`

Read-only warehouse visualization shared between pages. `WarehouseCanvas` is a generic pan/zoom Konva canvas
managing its own refs, scale and auto-fit; its root is a `position: relative` full-size `Box`, so **the caller
must wrap it in a container with a fixed height**. The caller also decides the `fill` colour per storage place
and may override the text label — that is why the render item type is the component's own, not the DTO.

`StoragePlaceNodeTree` is a read-only `SimpleTreeView` that builds the tree internally from a flat list, and
optionally shows a coloured dot per node when `hasOrderItems` is present. The optional `renderNodeActions(node,
isLeaf)` slot places actions at the right of each row; callers stop click propagation on interactive actions.

`WarehouseEditPage` has a **separate** `WarehouseCanvas` of its own with drag/resize/add behaviour — do not
confuse the two.

## `SortableNodeTree`

Drag-and-drop tree used only in `StoragePlaceDrawer` edit mode (`@dnd-kit`). Renders a recursive tree from a flat
`StoragePlaceNodeDto[]` (sorted by `order` then `name`); each sibling group is its own `SortableContext`.
**Only same-level reordering is allowed** — dragging across parent boundaries is a no-op. Fires
`onReorder(NodeOrderItem[])` with zero-based index positions for the affected siblings. `isDisabled` blanks all
actions and the drag cursor while API mutations are in flight.

## `ScannerBlock`

Orchestrates the full camera scan loop: acquires a stream via `useCameraStream` (the preferred device id
persists in `localStorage`), renders `ScanArea` / `ScanFrameOverlay` / `ZoomControls` / `CameraSelectDialog`,
and per frame tries the native `BarcodeDetector` first, where the browser has one, on the raw video frame. When
there is no detector or it finds nothing, the frame is captured to canvas, Otsu-binarized and decoded with
zxing-wasm — on every frame without a detector, on every second frame with one. Inverted (light-on-dark) codes
are covered by zxing-wasm's own `tryInvert`, on by default in its reader options. Both read DataMatrix, EAN13,
Code128 and QR — every type `PrintPage` prints (`utils/qrTools.ts`). Decoded values arrive via `onScanned`.
A frame is taken every 100 ms.

## `StorageNodePickerContent`

Shared body of the storage-node picker dialogs (`components/shared/`). Four tabs:

| Tab    | Behaviour                                                                                      |
| ------ | ---------------------------------------------------------------------------------------------- |
| Карта  | `WarehouseCanvas`; clicking a storage place selects it and jumps to the Схема tab              |
| Схема  | Storage place `Select` + `StoragePlaceNodeTree` scoped to it (parent nodes are not selectable) |
| Камера | `ScannerBlock`                                                                                 |
| Сканер | Hint text; the hardware scanner is bound globally via `useHardwareScanner` while `open`        |

**Scanning is warehouse-wide, not limited to the storage place chosen in the Схема tab.** The picker loads
`GET /api/warehouses/{id}/print` while open, which returns every node of the warehouse as `{id, name: string[]}`
(full path, root-first). A scan is resolved with `parseEntityBarcode`; only `storagePlaceNode` payloads are
accepted, anything else fails with an inline `Alert`. On a hit the picker calls `onSelect` with the node's full
path and also switches the Схема `Select` to the owning storage place, matched by the path root (`name[0]`) —
the print DTO carries no storage place id, so places sharing a name inside one warehouse can switch the dropdown
to the wrong one (cosmetic only; the selected node is still correct).

Each failed scan bumps a `scanKey` that remounts `ScannerBlock` so the camera re-arms.

A scan that arrives before the node list has loaded does **not** report "не найдено" — it shows «Ячейки склада
ещё загружаются, повторите сканирование» instead. If the list request failed, the scan triggers a `refetch` and
asks the user to scan again.

## `useNodeItemCount(nodeId, catalogItemId)`

Сколько штук одной позиции лежит в одной ячейке: `GET /api/storagePlaces/nodes/{nodeId}/item-count`. Возвращает
`number | null` — `null`, пока неизвестно. Считает и групповой остаток, и экземпляры `Unit`.

Ячейка адресуется сама по себе, без места хранения: дефолтная ячейка склада и отсканированная этикетка дают
голый `nodeId`, а `GET /api/storagePlaces/{id}/nodes?catalogItemId=` требует места. React-query кэширует по паре
`(nodeId, catalogItemId)`, поэтому дерево комплекта, где половина слотов смотрит в одну ячейку, шлёт один запрос
на пару, а не на слот.

## `useDefaultStorageNode(warehouseId, enabled?)`

Fetches the warehouse's default storage cell via `GET /api/warehouses/{id}/default-node`. Returns
`SelectedNode | null` — `null` while loading, on error, or when the warehouse has no default assigned. `enabled`
(default `true`) gates the query, e.g. to skip it for non-`standard` catalog item types that need no cell.

Used to pre-fill node pickers instead of requiring a manual pick every time — see
[orders-specification.md § Дефолтная ячейка склада](../domains/orders/fulfillment.md#дефолтная-ячейка-склада-в-фулфилменте)
for the override-over-default merge used in `AddFulfillmentDialog` / `BatchAssemblyDialog` (directly
`setState`-ing from inside a `useEffect` trips the `react-hooks/set-state-in-effect` lint rule).
`AddPlacementDialog` calls the same endpoint directly, since it only seeds initial state once and never merges
with a live override.

`useDefaultStorageNodeQuery(warehouseId, enabled?)` is the same query with the loading and failure states kept:
`{node, isPending, isError, error}`. Take it when the difference matters — the endpoint answers 404 for "no
default assigned", so collapsing that into the same `null` as a network failure would tell the user to go and
assign a cell they already have. `AutoAcceptDialog` uses it; `useDefaultStorageNode` is the thin wrapper that
returns just `node`.
