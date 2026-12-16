# Прогноз остатков и аналитика

[Фронтенд](README.md)

## Forecast

## `StockForecastChip`

`components/forecast/StockForecastChip.tsx` — takes a `StockForecastDto` and renders «12 дн.» /
«< 1 дн.» / «Нет в наличии» / «∞» in the colour of its `status` (`outOfStock` → `error`, `warning` → `warning`,
`ok` → `success`, `noConsumption` → `default`). `outOfStock` with a positive `stock` means the remainder runs
out within the day, so it reads «< 1 дн.»; «Нет в наличии» is kept for a stock that is already zero.
Everything else of `ChipProps` passes through; `size` defaults to `small`.

The chip knows nothing about the forecast table and fetches nothing itself — the column «Осталось дней» is
its first consumer, stock rows and `CatalogItemDrawer` are the next ones, and each of them already holds the
DTO.

> The colour comes from `status` and is never re-derived from `daysLeft`. A null `daysLeft` means "never runs
> out", and `null <= warningDays` is `true` in JS, so a comparison would paint «∞» as a warning.

## `ForecastBasePage`

`components/forecast/ForecastBasePage.tsx` is the whole forecast table: header, filters, pagination, the
settings dialogs and the item drawer. It takes `title` and an optional `warehouseId` scope, and the
`WarehousesSelect` is shown **only** when `warehouseId` is absent — the same shape as `ItemsBasePage`, which
it deliberately does not reuse: the columns, the sort rule and the mandatory warehouse differ enough that a
shared component would degrade into a bag of flags. Shared pieces come from components: `FiltersBar`, `SearchInput`,
`DataTableContainer`, `CatalogTypesFilter` (on `PHYSICAL_CATALOG_ITEMS`), `CatalogTagsFilter`,
`TableRowLoader`, `TableRowEmpty`, `CatalogItemLink`, `CatalogItemDrawer` via
`useDrawerSearchParamsState("catalogItem")`.

Two pages are thin wrappers around it and differ only in the scope they forward and the breadcrumbs they
draw: `StockForecastPage` (`/storage/forecast`, section `forecast` of `storageConfig.tsx` with
`TrendingDownIcon` and `statistics.view` / `statistics.view_assigned`, no scope — the warehouse select is
visible) and `WarehouseForecastPage` (`/storage/warehouses/:id/forecast`, `warehouseId` from the route, no
select). `WarehouseViewPage` links to the latter with a «Прогноз остатков» button next to «Остатки».

Search, warehouse, item types, tags, archive/variation filters and calculation flags use
`useSyncedWithQueryAndStorageState` with `stockForecast.*` storage keys shared by both pages.
URL values take priority over stored preferences. Explicit empty selections and disabled flags are
serialized too, so clearing a filter survives reopening the page. Search keeps its input debounce.

**The warehouse is mandatory.** In the unscoped page `WarehousesSelect` is the first control of the filter bar
and its value lives in `?warehouse=`. Until one is picked the list query is `enabled: false` and the table
shows «Выберите склад». The select carries `canAutoSelect`, so a user with exactly one warehouse gets it
filled in and loses the clear icon without the page counting warehouses itself.

Columns: Тип · Название · Артикул · ABC / XYZ · Остаток · В пути · Расход/день · Осталось дней (`StockForecastChip`) · Без остатка · Порог.
All but «ABC / XYZ» and the last two are sortable. «ABC / XYZ» shows `AbcChip` + `XyzChip`
(`components/analytics/abc/ClassChips`) or «—» — classes by the warehouse's consumption, not by sales (see
[stock-forecast-specification.md](../stock-forecast-specification.md#классы-abc--xyz)); the header tooltip names
`classWindowDays`. A row is `ForecastTableRow` (`components/forecast/ForecastTableRow.tsx`); a
variation row carries a chevron before its type chip that unfolds `row.members` right below it as tinted
rows of the same component — no extra request, the members come with the page. Which variations are
unfolded is local `useState`, not URL state, and it survives paging.
«В пути» shows `inTransit` or «—» when it is zero; the header tooltip spells out which receipts count. Below
the filter bar two checkboxes change the calculation, each kept in the URL: «Учитывать заказы на сборке»
(`?accountForAssembly=`) and «Учитывать в пути» (`?accountForInTransit=`), which adds `inTransit` to stock for
days left and status while «Остаток» keeps showing the shelf.
Once any variation is on the page, every row reserves the chevron slot so the type chips line up. Every
nested row keeps its own threshold editor. The table starts on `sortBy: "default"` — the composite rule (warnings first,
then ascending days left, «∞» last); clicking a column replaces that rule entirely, so `default` is not one
of the clickable columns and the URL carries no `sortBy` while it is in force. Getting back to it is the
third click on the active column, through `useTableSort(…, {clearable: true})`: asc → desc → default, which
drops `sortBy` and `sortOrder` from the URL. The flag is opt-in, so the two-state cycle of every other table
is unchanged.

The settings the page was computed under — `windowDays`, `useWeightedConsumption`, `timeZoneId`,
`warehouseWarningDays` — hang off an `InfoOutlinedIcon` beside the title («Расход за 30 дн., взвешенный»,
«Сутки по Europe/Moscow», «Порог склада 14 дн.»). The window, the averaging mode and the zone are warehouse
settings, not page filters, and the response is the only place the client learns which ones were applied.

> The icon is rendered **always** and merely fades to `opacity: 0` (with `pointerEvents: none`, so an
> invisible icon holds no tooltip) while there is nothing to tell, because the data behind it disappears on
> every query-key change (a filter, a page, a sort). As a line of its own that signature came and went on
> every request and shifted the page under the cursor. It sits inline in the heading — `fontSize: "0.7em"`
> and `verticalAlign: middle`, so it scales with whatever the header's font size is — and is painted
> `primary.main`. The same reasoning puts the applied zone of `StockMovementsPage` on an icon rather than a
> caption.

Filters: search (`?search=`), types (`?types=`), tags (`?tags=`), archive toggle (`?archived=`; starts on «Активные», `?archived=null` shows everything, as on `CatalogPage`),
«Товары» / «Вариации» (`?variations=`, both by default; sent as `isVariation`) and
the warning icon at the right edge with the «Только предупреждения» tooltip (`?warnings=true`, keeps `outOfStock` and `warning`).
«3D-печать» (`?printable=true`) keeps individual products eligible for print demands at the selected warehouse.
The control is available when the print module is enabled and the user can manage print demands on that warehouse.
The type filter narrows
physical rows only, so an empty type selection leaves just the variations; combined with «Товары» it disables
the query, as on the other catalog-filtered pages.

## `StockForecastSettingsDialog` / `StockWarningOverrideDialog`

Both live next to the page and are rendered **only** for `warehouses.edit` / `warehouses.edit_assigned`
(`useHasPermission`): those endpoints require the edit right for reading as well, so a viewer offered the
button would meet a 403 on opening it. With the right, «Настройки склада» is always on screen — without a
selected warehouse it is `disabled` with the tooltip «Сначала выберите склад», rather than appearing and
disappearing with the selection.

**`StockForecastSettingsDialog`** — `GET`/`PUT /api/stock-forecast/settings/{warehouseId}`. `stockWarningDays`,
`consumptionWindowDays` and `timeZoneId` are nullable, and null means "follow the system default", not zero:
an empty field submits `null` and shows `defaultWarningDays` / `defaultWindowDays` as its placeholder. The zone
is an `Autocomplete` over `Intl.supportedValuesOf("timeZone")`, `freeSolo` so the field still works where that
API is missing. `effectiveWarningDays` / `effectiveWindowDays` / `effectiveTimeZoneId` are shown as
«фактически применяется». Saving invalidates both the settings query and `stockForecastGetListQueryKey()`.

**`StockWarningOverrideDialog`** — `PUT /api/stock-forecast/overrides` with
`{warehouseId, catalogItemId, warningDays}`. The «Сбросить» button sends `warningDays: null`, which **deletes**
the override so the item inherits the warehouse again; it is not a write of the warehouse's current value,
which would freeze the item at that number. The button appears only when the row is already overridden. A row
whose `isWarningOverridden` is true marks its threshold with a pin icon.

The warehouse threshold shown under the field comes from `warehouseWarningDays` of the list response and is
`number | null`: while the list has not loaded the hint is dropped entirely rather than naming a threshold
nobody set.

## Analytics

## `AnalyticsSettingsDialog`

`components/analytics/`. One dialog for every analytics page; `group` picks the parameters that page's numbers
depend on (`channels` — `returnsMaturityDays`; `abc` — the ABC and XYZ boundaries, `xyzStep`,
`xyzMinIntervals`). A pair of boundaries is checked for order on the client against the value that will
apply, the default included, as the server does. `PUT /api/analytics/settings` is a full write, so the submit
sends `settings.saved` for every field the group does not show, plus the `version` it was opened with; a save by
someone else in between comes back as a root `analyticsSettingsModified` error. The mutation lives in the
dialog shell, so backdrop, Escape, Back and Cancel all wait for a running save; the form lives in a content
child rendered from `useRetainedValue`, so it mounts fresh on every open.

## Shared analytics pieces

`components/analytics/` also holds what every analytics page builds its filters and cards from:

| Piece | Role |
|-------|------|
| `AnalyticsPageHeader` | Page header: title with an info icon whose tooltip lists the applied settings, refresh, and the «Настройки» button with its `AnalyticsSettingsDialog` behind `analytics.settings` |
| `period/PeriodPicker`, `period/periodSelection`, `period/usePeriodParam` | Period presets, their URL form and the page / card period params |
| `ChannelsSelect`, `channelsQuery` | The shops + «Прямые» multiselect and its mapping onto `includeMarketplaces` / `marketplaceAccountIds` / `includeDirect` |
| `SummaryCard` | Card shell: title, `hint`, subtitle, actions on the right, a 2px fetch bar |
| `analyticsFormat` | `ru-RU` number, money, compact and percent formatting, channel labels |
| `charts/ChannelsLineChart`, `charts/chartSeries`, `charts/intervalLabels`, `charts/useChannelColor` | The line per channel over intervals with its dashed incomplete edges, the «Всего» sum, interval labels and the channel color |
| `charts/StepMeasureToggles`, `charts/TotalToggle` | Step (and measure) toggles and the «Всего» toggle of a line chart card |
| `charts/ChartFullscreenDialog` | A chart expanded to the whole tab with its own period, channel select and the «канал × интервал» table |
| `subjects/subjects`, `subjects/SubjectName` | What a per-item row is — position, article or card: toggle labels, tooltips and nouns, and the row's name (a catalog item link, or a card image with its offer id and shops) |

A piece used by one page only stays beside that page.

`ChannelsLineChart` takes the value format (`format`) for the tooltip, legend and table, and a separate
`axisFormat` when the full figure is too wide for the axis — money charts pass `formatCompact`. The y axis starts
at zero unless a value is negative. `ChartFullscreenDialog` knows nothing of a page's URL params: the page's own
fullscreen hook hands it `ChartFullscreenState` (period, channels, their setters and `close`), the presets its
period allows and, for a preset that sends no dates, the span the server reported.

`PeriodPicker` has two variants. `toggles` is for the filter row of a page and a fullscreen chart: preset
toggles, then the ‹ › stepper or the two date fields. `compact` is for a card header, where that row does not
fit: one text button naming the period (`III квартал 2026`, `01.09 — 28.09.2026`, or the preset name for «Как у
страницы» and the rolling presets, whose dates show on hover), flanked by ‹ › for a calendar preset. The button
opens a `Popover` with the preset list; «Произвольный» keeps it open and shows the date fields under the list.
The popover is a menu like a `select`, not an overlay: it holds no history entry, since every pick is written to
the URL with `replace`.

A `SummaryCard` header follows two rules. The subtitle carries only the card's headline figures; a note on how
to read or use the card goes to `hint`, an info icon beside the title. Actions go in a fixed order — the card's
own toggles, the channel select, the period, the expand button last — and wrap to the right edge when the card
is narrow.
