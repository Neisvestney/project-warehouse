# Приёмка и инвентаризация

[Фронтенд](README.md)

## `ReceiptPage`

Detail page for a single receipt (`/operations/receipts/:id`). Shows receipt metadata with an inline edit form
(PATCH) and status action buttons. The receipt list shows the planned and received totals, with a dash for
the plan when the planned total is zero. When the planned total is positive, `ReceiptItemsSection` shows
the planned quantities and, during and after processing, both the detail summary and the item rows show
the difference between the received and planned quantities. During and after processing, item rows also show
received quantities and placements. Planned quantities are entered in `ReceiptItemsEditorDrawer`.

**Status transitions rendered as action buttons based on `receipt.status`:**
- `draft` → **Запланировать** + **Редактировать состав** (opens `ReceiptItemsEditorDrawer`) + **Удалить**
- `planned` → **Начать приёмку** + **Редактировать состав** + **Вернуть** + **Отменить**
- `processing` → **Авто приёмка** + **Завершить** + **Вернуть** + **Отменить** (Вернуть/Отменить disabled if any placements exist)
- `finished` → **Вернуть в обработку**
- `canceled` → read-only, no actions

`receivedCount` is editable only in `processing` (PATCH `.../received-count`), and placements can only be
deleted there.

**Авто приёмка** opens `AutoAcceptDialog` — the confirmation for `POST /api/receipts/{id}/auto-accept`. It
takes the warehouse default node from `useDefaultStorageNodeQuery` and previews the plan built by
`buildAutoAcceptPlan(items)` in `receiptUtils.ts`, which mirrors the server rule: how many Standard items are
touched, how many of them get a received count, and how many pieces land in the cell. Two groups the server
skips get their own warnings — serialised items that still need a cell, and items already placed beyond their
target. Confirm is disabled when the warehouse has no default cell or nothing needs doing, and a failed
default-node request reads as a failed request rather than as "no cell assigned". The mutation's pending state
is lifted to the page so the status buttons cannot fire while the receipt is being rewritten.

`ReceivedCountInput` holds its edit as a `draft` that is `null` while the field is untouched, falling back to
`item.receivedCount`. That is what lets an outside write — auto-accept — reach an already-mounted input; keying
the component by the count would do the same but yanks focus out of the field on Enter-to-save.

Items are selectable in every status through `useSelectedItems` (over the search-filtered list in `processing`).
The header's **Печать** and **Этикетки** act on the selection, or on every item while nothing is selected, and show
the selected count, next to a clear button — the header checkbox reaches only the rows the search leaves visible.
Both read the selected rows from the current `receipt.items` by id, since the hook refreshes
only the rows the search leaves visible. **Этикетки** opens
[`CatalogLabelsPrintDialog`](catalog.md#cataloglabelsprintdialog) with the per-item count mode — the
planned count in `draft`/`planned`, the received count otherwise. **Разместить (N)** appears in the header (a
floating button on phones) only in `processing` with `receipts.process_assigned` and takes the Standard items of
the selection into `BatchStandardPlacementDialog`.

## `StocktakePage`

Detail page (`/operations/stocktakes/:id`) whose **body swaps with the status**, because the three phases are
genuinely different screens:

- `planned` / `draft` → `StocktakeNodesSection` — the scope. Cells are added via the shared `SelectNodeModal`
  and removed through a `ConfirmDialog` that warns when counted lines would be discarded. Every change PUTs the
  full id list. A cell already in another stocktake's scope is accepted here — the overlap is only rejected
  against a running count, by `POST /start` and by scope edits on an already-started document. Both 422s
  surface through the snackbar.
- `inProgress` → `StocktakeCountingSection` — one `StocktakeNodeAccordion` per cell plus **Показать расхождения**.
- `finished` / `canceled` → `StocktakeResultSection` — read-only, rendered from `appliedDelta` and never from
  live stock. Lines with a non-zero `appliedDelta` come first in each cell, both halves keeping catalog order;
  below `sm` the tables become cards.

Action buttons by status: `draft` and `planned` both get **Начать** (`POST /start`) / **Отменить** / **Удалить**;
`draft` additionally gets **Запланировать** (`POST /schedule`) when the type is `scheduled` and a planned date is
set, and `planned` gets **Вернуть в черновик** (`POST /to-draft`). **Начать** and **Запланировать** are disabled
until at least one node is in scope; `inProgress` → **Завершить** (opens `StocktakeDifferencesDialog`) /
**В черновик** / **Отменить**; terminal → none. All mutations return the full `StocktakeDto` and are written
into the cache with `setQueryData`.

**`StocktakeNodeAccordion` (the counting editor).** Cell stock is fetched lazily (`enabled: expanded`) from
`GET /api/stocktakes/{id}/nodes/{nodeId}/stock` — the stocktake-owned endpoint, so counting needs no warehouse
permissions.

Displayed rows are **derived, never stored in an effect**: `useMemo` merges live stock with the already-saved
lines, then applies three pieces of local state — `edits` (per-row overrides), `added` (surpluses), `removed`
(keys). A refetch therefore refreshes the baseline without discarding what the operator typed, and `dirty` is
simply "any of the three is non-empty". `buildDraftRows` (in `stocktakeDraft.ts`) implements the merge: every
live position defaults to *counted = expected* so only discrepancies need touching, and saved lines with no live
counterpart are appended — those are surpluses entered earlier.

**Row order follows the catalog list** — archived items last, then by name, serial units of one item by
inventory number in natural order («2» before «10», `SortExtensions.InventoryNumberComparer` on the server). The server returns node stock and document lines in that order (`GET .../stock` and the
document mapping both sort in memory with `OrderLikeCatalog`). The client only interleaves the standard and unit lists with surpluses via
`compareDraftRows`, so a surplus added from `StocktakeAddItemModal` lands in its alphabetical place, not at the
bottom.

Standard rows use `ClampedIntegerField` with an explicit **`min={0}`** — the component defaults to `min = 1`,
which would make a zero count impossible to enter. Unit rows are a «Найден» checkbox (unchecked ⇒
`countedQuantity = 0`). Only rows with `expected === 0` can be deleted; pre-populated rows are set to zero
instead, so "искали — нет" stays an explicit finding.

Each accordion saves independently (`PUT .../nodes/{nodeId}/items`), so two operators can count different cells
without clobbering each other.

While the stocktake is `inProgress` the accordion header carries a printer icon that opens
`StocktakeNodePrintPage` for that cell in a new tab (`openStocktakeNodePrintPage` from `@/utils/printUtils`).

The rows themselves are `StocktakeCountRows`: a table on desktop and, below `sm`, one outlined card per row
(name and inventory number on top, delete icon in the corner, the count control labelled «Посчитано» / «Найден»
next to «Ожидается» and «Δ», the note field underneath). The action bar (surplus + save) is `position: sticky; bottom: 0`
on every screen size, so a long cell keeps **Сохранить** in reach while scrolling; on a phone its buttons stack
full-width and `StocktakeAddItemModal` opens full-screen. `StocktakeItemName` renders the name + monospace inventory
number in all three stocktake screens.

**`StocktakeDifferencesDialog`** is the only path to `POST /finish`. It renders `GET /{id}/differences`: totals,
a per-cell table with a «Что будет сделано» column, `missingFromDocument` rows highlighted and labelled
«нет в документе — будет списано», and a `problems` block that disables the finish button. Within a cell the
server puts lines that change stock first (`resolution ≠ noChange`), then the rest in catalog order. Below `sm`
the dialog is full-screen and each line is a card. This is deliberate —
the cell-is-authoritative rule is destructive by omission and must never be applied blind.
