# Теги, хранилище и настройки маркетплейсов

[Фронтенд](README.md)

## `TagsSettingsPage` (Теги)

`/settings/tags`, requires `tags.manage`. One tab per tag kind (`receipt`, `order`, `writeoff`, `stocktake`,
`catalogItem`) kept in `?kind=` via
`useSyncedWithQueryState` — `ALL_TAG_KINDS` and the Russian labels live in `tagKinds.ts`, so a new kind on the
backend is one entry there plus one enum value in the generated `TagKind`.

The table reads `GET /api/tags?kind=` — name, `usageCount` and the row actions. `TagDialog` serves both create
and rename: with `tag === null` it posts `{kind, name}`, otherwise it puts the name to `/api/tags/{id}`. Names
are unique per kind, and the duplicate comes back as a 422 on the `name` field, so `useRhfApiErrors` puts it
under the input.

Deletion goes through `ConfirmDialog` and always states the count: «Тег привязан к N приёмок — привязка будет
снята со всех». The tag is deleted regardless — the count warns, it does not block, because the alternative
would be asking someone to unbind a tag from a hundred receipts by hand.

The page watches `("tags", empty guid)` — the backend publishes the list as one object — and on `entityChanged`
invalidates every tag list, not one: `tagsGetAll`, `catalogGetTags` and `DOCUMENT_TAGS_QUERY_IDS` from
`components/tags/documentTags.ts`. The pickers inside the catalog and the documents read their own module's
endpoint, so their caches would otherwise keep
showing a renamed tag under its old name and offering a deleted one until a reload. There is no edit lock: rows
are independent and a rename is one field.

## `StorageSettingsPage` (Хранилище)

`/settings/storage`, requires `system.view`. A shell with two tabs kept in `?tab=` via
`useSyncedWithQueryState`; each tab fetches only when it is shown, so the DB catalog query is not paid for by
someone looking at files.

**`FilesTab`** — read-only view of `GET /api/system/storage`: a row of counter cards (файлов, общий объём, кэш
превью, не привязано), a determinate `LinearProgress` for disk usage that turns warning above 75 % and error
above 90 %, a by-content-type table with an inline bar per row, and the ten largest files — their names open
`FileViewerModal`.

**`DatabaseTab`** — `GET /api/system/database`: counters (размер БД, из них таблицы, индексы, строк), then one
expandable row per `AppEntityType` listing the tables inside it. Labels and icons come from `entitiesTypes` in
`utils/appEntityUtils.tsx` rather than a second list — that `Record<AppEntityType, …>` is exhaustive, so a new
entity type fails `typecheck` until it is named. `unknown` is rendered as «Прочее». Row counts are planner
estimates and print «—» when a table has never been analysed; never present them as exact.

> **Design decisions — do not undo these without a reason.**
> - **No chart library, and none should be added for this page**: four numbers do not justify the dependency at
>   the `chrome >= 49` build target, and a table with inline bars reads better than a pie chart anyway.
> - **There is deliberately no «run the collector now» button** — collection is scheduled, and the orphan card
>   says when files go. Disk figures are cached server-side; the page shows «по состоянию на …» from
>   `diskStatsAt`.

> Not to be confused with `StoragePage` («Места хранения»), which is about warehouse storage places.

## `MarketplacesPage` / `MarketplaceAccountCreatePage`

The account list at `/marketplaces` sorts on **Магазин** and **Синхронизация** only — the backend
`MarketplaceAccountSortBy` accepts nothing else. **Подключить магазин** requires `integrations.edit`.

The create form at `/marketplaces/new` offers Ozon only for now, and **has no name field**:
`MarketplaceAccount.Name` comes from the marketplace's own seller info and is overwritten by every sync; until
the first run the server stores a `Ozon ••••1234` placeholder. An inline `Alert` says so, otherwise the missing
field reads as a bug.

`TestConnectionButton` probes the credentials before the record exists (the route id is ignored when the body
carries an `apiKey`). On submit the server enqueues the first sync itself when the account is active, so the
client does not call `/sync` after creating.

> **Note:** `input[type=number]` hands RHF a string. Numeric fields are coerced with `Number(...)` at submit —
> the API rejects `"30"` for an `int`.

## `AutoMapRulesPage`

Auto-mapping rules at `/marketplaces/auto-map-rules`, reached from **Правила автосопоставления** in the
account-list header. The rules are global — one set for every shop — so the page is a sibling of the account
list, not a tab on an account. It is a subroute in `marketplacesConfig.tsx`; react-router ranks the static
segment above `:id`, so the two never collide.

One unpaginated table ordered by **Приоритет** descending — the order the backend applies them in, highest first. The **Активно** switch
saves through the same `PUT` as the dialog, sending the row unchanged apart from `isEnabled`. A rule whose
target is archived carries an **Архив** chip — informational only, the rule still applies. The search field
in the header goes to the endpoint's `searchString`, which matches the rule value and the target's name and
article. A `TableInfoBar` above the table shows the row count — **Всего правил**, or **Найдено** while a search
is on; the endpoint returns a bare list, so the page has no total beside the filtered one. Everything that
mutates requires `integrations.map`; without it the page is read-only.

**Сопоставить карточки** in the header opens `AutoMapCardsDialog` with an account picker, so the rules can be
run over several shops at once; **Перепривязать внешние заказы** next to it opens `RebindExternalOrdersDialog`
the same way.

### `AutoMapCardsDialog`

`pages/MarketplacesPage/components/AutoMapCardsDialog.tsx`, the single client of `POST /accounts/cards/auto-map`.
With `accountId` the run is fixed to that account; without it the dialog lists `/accounts/short` in a
`MarketplaceAccountPicker`. Switches: **Перебивать автоматически сопоставленные**, **Перебивать сопоставленные
вручную**, **Сбрасывать привязку, если новое совпадение не найдено** (enabled only with one of the first two)
and **Пробный прогон**, on by default. The result view lists only changed cards — card, «Было», «Стало» with the
mapping source, plus the shop column when several were picked — under a summary of mapped / remapped /
cleared / remaining. A dry-run result offers **Применить**, which repeats the same request with `dryRun: false`.
A real run invalidates `marketplacesGetCards`, `marketplacesGetAccount` and `marketplacesGetUnmappedCount`.

The shell owns the `Dialog`, the mutation and the last result (request + response) in its own state — a repeated
`mutate()` clears the mutation's `data` while pending, so the dry-run preview stays on screen during
**Применить** and after a failed apply. The form lives in a `…Content` child kept alive by `useRetainedValue`;
result and mutation are reset in `onExited`. Turning on both «Перебивать сопоставленные вручную» and the reset
switch shows a `warning` `Alert`: most manual mappings are exactly the ones heuristics cannot find. Closing and
Back are refused while the request is in flight.

### `RebindExternalOrdersDialog`

`pages/MarketplacesPage/components/RebindExternalOrdersDialog.tsx`, the single client of
`POST /accounts/external-orders/rebind`. Same shell / content split, account handling and dry-run flow as
`AutoMapCardsDialog`. The form is a **С даты** date field — sent as the start of that local day — and the
**Пробный прогон** switch. The result lists one row per card and catalog item its lines leave — card, «Было»
(«не сопоставлено» for blank snapshots), «Стало», order count — under an orders / lines summary. A real run
invalidates `ordersGetAll` and `ordersGetById`. Business rules are in
[marketplaces-orders-specification.md](../marketplaces-orders-specification.md#перепривязка-внешних-заказов).

`AutoMapRuleDialog` serves both create and edit (`rule === null` means create) and picks the target with the
shared `CatalogItemsSelect`, restricted to `standard | unit | bundle | variation`. An invalid regular expression
comes back as a 422 on `value` and lands on the field through `useRhfApiErrors`.

Collaboration follows `RolesSettingsPage`: the rules are one versioned object, so `useEditLock` claims them
under `marketplaceAutoMapRules` with an empty guid, `EditLockBanner` and `StaleDataBanner` sit above the table,
and `AppBreadcrumbs` carries `viewersOf` for the same key. An open dialog counts as `isDirty`, so a concurrent
save warns instead of silently reloading under the form.

**The claim waits for intent.** `enabled` is gated on a sticky `hasEditIntent` flag raised by opening either
dialog or flipping the **Активно** switch — most visitors only read the page, and claiming on arrival would
lock them all out of each other. Watching and the staleness warning run from the first render regardless; only
the `acquire` call is deferred.

## `MarketplaceAccountPage`

Account shell at `/marketplaces/:id`. Header shows the sync status chip plus **Синхронизировать**
(a `Menu` picking scope: Всё / Склады / Карточки, requires `integrations.sync`), **Изменить** and **Удалить**
(both `integrations.edit`).

Four tabs — **Обзор**, **Склады**, **Карточки**, **История** — live on a single route with the active tab in
`?tab=` (see the tabbed-page convention in [frontend-state.md](../frontend-state.md)). The Склады and Карточки
tabs are hidden unless the account's `capabilities` declare them; a `?tab=` pointing at a hidden tab falls back
to Обзор. Only the active tab is mounted, so background tabs hold no queries.

While `lastSyncStatus === "running"`, the account query and the run-history query poll at 3 s and stop on their
own afterwards. The realtime stream is the primary channel here — the page subscribes with `useEntityWatch` and
this polling is the fallback for when no subscription is confirmed (see
[frontend-realtime.md](../frontend-realtime.md)).

Tabs:
- **Обзор** — connection details, seller details (юрлицо, ИНН, ОГРН, форма собственности), the
  **Организация** block (linked organization, link mode, a warning when the account's INN differs from the
  organization's; **Изменить** under `organizations.edit` opens `AccountOrganizationDialog`), synced-data
  counters, `SyncErrorAlert` for `lastSyncError`, and a hard error alert when `credentialsUnreadable` (the Data
  Protection key ring was lost and the key must be re-entered).
- **Склады** — sortable table with an inline `WarehousesSelect` per row saving on change; unmapped rows carry a
  warning icon, the Seller API status renders as a `WarehouseStatusChip`. `?archived=` toggles archived
  warehouses.
- **Карточки** — image, название, артикул, цена, обновлена, SKU, позиция каталога, `CardMappingChip`. Filters
  in URL (`?search=`, `?mappingState=`, `?archived=`); **`mappingState` defaults to `unmapped`** because that is
  the working list. **Сопоставить автоматически** opens `AutoMapCardsDialog` fixed to this account, **Перепривязать внешние
  заказы** — `RebindExternalOrdersDialog`, likewise. Clicking a row opens `CardMappingDialog` (requires `integrations.map`); a mapped
  row's catalog cell is a `CatalogItemLink` opening `CatalogItemDrawer` (the tab is wrapped in
  `CatalogItemDrawerHost`, drawer state in `?catalogItem=`). The thumbnail is a `CardImage` — opens the
  full-size marketplace image in a new tab.
- **История** — run history. The **Обработано** column is `syncRunProcessedTotal` — the sum of the
  `*Processed` counters of the sections the run's scope covers (`SYNC_SCOPE_SECTIONS`: склады, карточки,
  заказы, возвраты); **Новых** is `syncRunCreatedTotal` — the same sum over the `*Created` counters (склады
  have none). Clicking a row or its info button opens `SyncRunDetailsDialog` with the run's `SyncErrorAlert`, the full
  per-section breakdown (created / updated / archived / auto-mapped / skipped) and `SkippedOrdersList`; an open
  dialog shows the refetched copy of the run while it stays on the current page.
  `MarketplaceSyncStatus.canceled` is reserved and never produced by the current backend.
