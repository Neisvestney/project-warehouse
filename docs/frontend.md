# Frontend Architecture

Shell-level architecture: stack, layering, routing, providers, cross-cutting conventions and the API client.
Only what the code cannot say — anything derivable by opening a file is deliberately absent.

Companion documents:
- [frontend-components.md](frontend-components.md) — reusable components and feature modules
- [frontend-state.md](frontend-state.md) — URL state, form hooks, MobX↔RHF bridge
- [frontend-realtime.md](frontend-realtime.md) — SSE stream, watches, presence, edit locks

[Все разделы фронтенда](frontend/README.md)

## [Tech Stack](frontend/architecture.md#tech-stack)

### [React Compiler](frontend/architecture.md#react-compiler)

### [TypeScript tooling note](frontend/architecture.md#typescript-tooling-note)

## [Directory layering](frontend/architecture.md#directory-layering)

## [Routing](frontend/architecture.md#routing)

### [Checking permissions](frontend/architecture.md#checking-permissions)

## [Cross-cutting conventions](frontend/conventions.md#cross-cutting-conventions)

### [Date-only values](frontend/conventions.md#date-only-values)

### [Таблицы на узких экранах](frontend/conventions.md#таблицы-на-узких-экранах)

### [Inline error branches](frontend/conventions.md#inline-error-branches)

### [Номер отправления](frontend/conventions.md#номер-отправления)

### [Resolving catalog ids](frontend/conventions.md#resolving-catalog-ids)

### [Invalidating by operation](frontend/conventions.md#invalidating-by-operation)

### [Downloading a generated file](frontend/conventions.md#downloading-a-generated-file)

### [Telemetry](frontend/conventions.md#telemetry)

### [`pluralUtils`](frontend/conventions.md#pluralutils)

#### [Pluralization inside error templates](frontend/conventions.md#pluralization-inside-error-templates)

## [Pages](frontend/pages.md#pages)

### [User pages](frontend/pages.md#user-pages)

### [`PrintPage`](frontend/pages.md#printpage)

### [Paper sheets — `PrintTablePage`](frontend/pages.md#paper-sheets--printtablepage)

### [`StocktakeNodePrintPage`](frontend/pages.md#stocktakenodeprintpage)

### [`ReceiptPrintPage`](frontend/pages.md#receiptprintpage)

#### [Barcode payload format](frontend/pages.md#barcode-payload-format)

### [`ReceiptPage`](frontend/inventory-pages.md#receiptpage)

### [`StocktakePage`](frontend/inventory-pages.md#stocktakepage)

### [`OrdersAssemblyPage` — диалоги фулфилмента](frontend/assembly-page.md#ordersassemblypage--диалоги-фулфилмента)

### [`StockMovementsPage`](frontend/stock-pages.md#stockmovementspage)

### [`StockForecastPage`](frontend/stock-pages.md#stockforecastpage)

### [`CatalogPage`](frontend/stock-pages.md#catalogpage)

### [`ItemsBasePage` and the inventory-scope pages](frontend/stock-pages.md#itemsbasepage-and-the-inventory-scope-pages)

### [`WarehouseViewPage` / `WarehouseEditPage`](frontend/stock-pages.md#warehouseviewpage--warehouseeditpage)

### [`TagsSettingsPage` (Теги)](frontend/settings-pages.md#tagssettingspage-теги)

### [`StorageSettingsPage` (Хранилище)](frontend/settings-pages.md#storagesettingspage-хранилище)

### [`MarketplacesPage` / `MarketplaceAccountCreatePage`](frontend/settings-pages.md#marketplacespage--marketplaceaccountcreatepage)

### [`AutoMapRulesPage`](frontend/settings-pages.md#automaprulespage)

#### [`AutoMapCardsDialog`](frontend/settings-pages.md#automapcardsdialog)

#### [`RebindExternalOrdersDialog`](frontend/settings-pages.md#rebindexternalordersdialog)

### [`MarketplaceAccountPage`](frontend/settings-pages.md#marketplaceaccountpage)

## [Providers (in `App.tsx`)](frontend/theme.md#providers-in-apptsx)

## [Theme and color mode](frontend/theme.md#theme-and-color-mode)

### [Pre-mount paint](frontend/theme.md#pre-mount-paint)

### [Browser theme color](frontend/theme.md#browser-theme-color)

### [Dark scheme](frontend/theme.md#dark-scheme)

### [Chip colors](frontend/theme.md#chip-colors)

## [Build output and caching](frontend/build.md#build-output-and-caching)

## [PWA](frontend/build.md#pwa)

### [Update checks](frontend/build.md#update-checks)

### [`InstallPrompt` / `UpdatePrompt`](frontend/build.md#installprompt--updateprompt)

## [Dev Proxy](frontend/build.md#dev-proxy)

## [Path Alias](frontend/build.md#path-alias)

## [API Client](frontend/api-client.md#api-client)

### [Regenerating](frontend/api-client.md#regenerating)

### [Runtime setup](frontend/api-client.md#runtime-setup)

### [Refresh outcomes](frontend/api-client.md#refresh-outcomes)

### [Cross-tab authentication](frontend/api-client.md#cross-tab-authentication)

### [Reading the access token](frontend/api-client.md#reading-the-access-token)

### [Using generated hooks](frontend/api-client.md#using-generated-hooks)
