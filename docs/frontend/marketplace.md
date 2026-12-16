# Маркетплейсы, организации и теги документов

[Фронтенд](README.md)

## Marketplace

## `marketplaceUtils`

`components/marketplace/marketplaceUtils.ts` — label and colour maps for the marketplace enums plus
date/duration/price formatters. It sits in `components/` because the marketplace pages, `MarketplaceAccountChip`
and `appEntityUtils` all read it.

Yandex Market connection loads available FBS campaigns for the entered key and requires explicit selection.
Editing the key invalidates that list. Each account keeps one immutable campaign; the overview shows its business
and campaign IDs, and credential rotation must retain access to both.

`hasCapability(capabilities, flag)` exists because `MarketplaceCapabilities` is a **`[Flags]` enum**:
`JsonStringEnumConverter` sends a combination as one comma-separated string (`"warehouses, cards, sellerInfo"`),
which the generated union of single values does not describe. **Never compare `capabilities` with `===`.**

## Chips and alerts

- **`MarketplaceStatusChip`** — colours `MarketplaceSyncStatus`, and renders «Не синхронизировался» when the
  status is `null`: a freshly created account has none, and an empty cell would read as a failure.
- **`CardMappingChip`** — `isMappedToArchivedItem` **wins over the source** and renders a warning chip
  «Привязана к архивному товару»; otherwise the mapping source is shown. Renders nothing for an unmapped card.
- **`WarehouseStatusChip`** — renders the marketplace-agnostic `MarketplaceWarehouseDto.status`
  (`active`/`inactive`/`unavailable`). The per-marketplace wording is collapsed into these three server-side
  (see [marketplaces-specification.md](../marketplaces-specification.md)); `externalStatus` still travels along and
  shows up as a tooltip, so «почему недоступен» stays answerable.
- **`SyncErrorAlert`** — renders an `AppFieldError` as a localized alert. The message comes from
  `resolveErrorMessage` (`code` + `args`); the English `detail` is **never** displayed. When
  `args.marketplaceResponse` is present it is appended as a monospace block — that is the raw marketplace body,
  already truncated server-side.
- **`TestConnectionButton`** — probes credentials without saving them. `accountId="new"` works before the
  account exists, because the server ignores the route id when the body carries an `apiKey`.

## `CardImage`

`components/marketplace/CardImage.tsx` — the marketplace card thumbnail, shared by the account cards tab, the
order items section and the ABC analysis. The one place in the app where the image lives on a foreign host.
Without a `src` it is a plain letter `Avatar`; with one it wraps `FileImage` in external mode (direct `src`, `referrerPolicy="no-referrer"`, no resize) under a
tooltip and hover overlay, and opens `FileViewerModal` on click rather than a new tab. Click propagation is
stopped so it does not also trigger the surrounding row.

## Organizations

## `OrganizationsSelect`

`components/organizations/OrganizationsSelect.tsx` — single-value `Autocomplete` over `GET
/api/organizations/short`. The whole list is loaded once and filtered locally, unlike `WarehousesSelect`:
organizations are a handful of rows. Takes `value: string | null` and `onChange(id | null)`; options show the
name with the INN underneath. Needs `organizations.view`.

## Document tags (`src/components/tags/`)

Receipts, orders, write-offs and stocktakes share one set of tag components keyed by `kind: DocumentTagKind`.
The picker, the bulk dialog and the bulk hook take the wider `TagPickerKind` (`DocumentTagKind | "catalog"`), so
the catalog list reuses them for its own tag pool; the filter and `DocumentTagsRow` stay document-only.
`documentTags.ts` is the only place that knows which generated endpoint serves which kind:
`documentTagsQueryOptions(kind, search?)` and `createDocumentTag(kind, name)`. The per-kind responses are all
`{id, name}`, so the options are cast to one type there and nowhere else. A new tagged document adds one arm to
each switch and one id to `DOCUMENT_TAGS_QUERY_IDS`.

- **`DocumentTagsFilter`** — list-page and metric filter: `TagFilterAutocomplete` over the whole tag list of one
  kind, loaded once and filtered client-side. List pages keep the condition in `?tags=` via `useTagFilterState`;
  the assembly worklist also remembers it, see [`OrdersAssemblyPage` grouping](fulfillment.md#ordersassemblypage-grouping). A
  metric stores the two halves in `{kind}TagIds` and `excluded{Kind}TagIds`.
- **`DocumentTagsAutocomplete`** — free-solo picker over tag objects that creates a typed name on selection
  (the synthetic «Создать «…»» option).
- **`DocumentTagsRow`** — the «Теги» `InfoRow` of every tagged document page. Tags are editable in any status, so
  the row edits itself instead of joining the status-gated info form and calls `save(tagIds)` on every change; the
  page passes a mutation of `PATCH /{module}/{id}/tags` that writes the returned DTO into its cache.
- **`TagChips`** — read-only chips, a dash when empty; used in table cells and in `DocumentTagsRow`.
- **`BulkTagsMenu`** — the «Метки» bulk action's anchored menu. «Добавить / Снять» opens a searchable tag list
  inside the same popover, with a back item. Selecting a tag immediately applies it to the captured selection.
  Search filters the module's full tag list locally. In add mode, a nonempty name without an exact
  case-insensitive match offers «Создать и добавить»: creation updates the tag cache before applying the batch,
  so a failed batch can be retried with the existing tag. Remove mode only offers existing tags.
  The initial menu position centers it on the pointer; its top-left anchor stays fixed as the content grows,
  subject to viewport margins. Keyboard activation
  uses the action item's bottom-left corner as the anchor point.
  Loading appears as an absolute overlay over the menu without taking up layout space.
  Pending operations disable selection and dismissal; errors stay inside the menu, and success closes it
  with a notification. The menu retains its content during exit and supports Back through `useBackClosable`.
- **`useBulkTagsAction`** — the «Метки» bulk action in the `{getAction, dialogs}` shape; `dialogs` contains the menu.
  The hook captures selected ids and the click position before the toolbar dropdown closes. The module passes its
  generated `…BatchUpdateTagsMutation()`, an `invalidate` callback, its noun and
  `notFound: {code, numbersArg?, formatNumber?}` — the 404 code and the arg that lists the blocking documents, which
  the hook turns into «Не найдены или недоступны для редактирования: …». Without `numbersArg` (catalog items have
  no numbers) the message is just the `count`: «Не найдено: N позиций». Orders wrap it in
  `useOrderTagsBulkAction`; the receipt, write-off and stocktake lists and `CatalogPage` call it directly.

## Tag filters (`TagFilterAutocomplete`)

Every tag filter edits a `TagFilter` (`features/tags`): `{include, exclude}` — any of `include` and none of
`exclude`, a tag id in one list at most. The API takes the halves as `tagIds` and `excludedTagIds`
(`DirectTagIds` / `DirectExcludedTagIds` in analytics); `isTagFilterActive` feeds `FiltersBar`'s `activeCount`.

`TagFilterAutocomplete` is the shared control under `CatalogTagsFilter` and `DocumentTagsFilter`; the wrappers
only load the tag list. Clicking an option row toggles it as included, as in any multiselect, and the ⊘ button at
the row's end excludes the tag or lifts its exclusion without closing the popup. In the field an excluded tag is an
`error` chip with the ⊘ icon; clicking a chip switches it between included and excluded. «Выбрать все» includes
every tag that is not excluded; «Снять выбор» clears both halves.

`useTagFilterState(key = "tags")` keeps the condition in one URL param: ids comma-joined, an excluded id prefixed
with `-` (`?tags=a,b,-c`); a plain id list is the include-only case.
