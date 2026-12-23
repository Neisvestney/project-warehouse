# Project Warehouse — документация

Project Warehouse — складское приложение со сканированием штрихкодов и QR-кодов, управлением пользователями и ролевым доступом.

| Что нужно узнать | С чего начать |
|---|---|
| Как работает система | [Карта предметных областей](domains/README.md), [3D-печать](domains/printing/README.md), [полный указатель](#docs-index) |
| Как устроен клиент | [Карта фронтенда](frontend/README.md) |
| Как внести изменение в код | [Рецепты разработки](#recipes) |
| Что планируется | [Планы и идеи по областям](plans/README.md) и [отложенные задачи](backlog.md) |
| На чём основан выбор алгоритма печати | [Исследование](research/printing/month.md) и [проект решения](architecture/decisions/0001-print-scheduling.md) |
| Как писать и обновлять документы | [Правила документации](writing.md) |
| Как запустить проект | [Локальная разработка](#local-dev-setup) |

## Architecture

```
src/
  ├── projectwarehouse.client/   React 19 + TypeScript PWA (Vite)
  ├── ProjectWarehouse.Server/   ASP.NET Core 10 REST API
  │     ├── Controllers/         HTTP layer
  │     ├── Services/            Business logic
  │     ├── Domain/              EF Core entities
  │     ├── Infrastructure/      Auth handlers, permissions, error helpers
  │     ├── Models/              Request/response DTOs
  │     ├── Data/                DbContext, migrations, seeder
  │     └── Migrations/          EF Core migrations
  └── Marketplaces/              Generated marketplace API clients (Ozon, WB, YM, Avito)
tests/
  └── ProjectWarehouse.Server.Tests/   xUnit tests of the pure calculators (`dotnet test`)
tools/
  └── ProjectWarehouse.Ops/      Deploy/backup CLI, own solution (`ProjectWarehouse.Ops.slnx`)
```

**Backend:** ASP.NET Core 10, Entity Framework Core, PostgreSQL, ASP.NET Core Identity, JWT Bearer auth, Quartz, NetVips  
**Frontend:** React 19, TypeScript 6, Vite 8, MUI v9, React Router v7, PWA (vite-plugin-pwa), zxing-wasm

## Docs Index

Здесь собраны бизнес-правила, ограничения и общие соглашения. Контракты API, DTO, перечисления,
права и коды ошибок сверяйте по XML-комментариям контроллеров, `src/projectwarehouse.client/src/api/types.gen.ts`
и Scalar на `/scalar`.

**Conventions and cross-cutting**

| File | Contents |
|------|----------|
| [api.md](api.md) | API conventions (pagination, filtering, day boundaries and `X-Time-Zone`), JWT auth, refresh rotation, SecurityVersion invalidation |
| [permissions.md](permissions.md) | The `_assigned` convention, notable access rules, where access is checked, RBAC + direct permissions |
| [errors.md](errors.md) | `AppProblemDetails` envelope, field-path conventions, persisted errors, controller helpers |
| [validation.md](validation.md) | Validation pipeline, `[JsonRequired]`, ModelState mapping |
| [backend-patterns.md](backend-patterns.md) | Recurring backend patterns — controller logic in services, search, inheritable fields, list sync, background work, access rules, enums |
| [entity-audit-log.md](entity-audit-log.md) | Entity audit log — before/after diffs of every mutation, how to add tracking to a method, Action/ActionData |
| [observability-specification.md](observability-specification.md) | Telemetry — OpenTelemetry traces and logs, file archive on prod, local analysis stack |
| [backlog.md](backlog.md) | Отложенные задачи и условия возврата к ним |

**Frontend**

| File | Contents |
|------|----------|
| [frontend.md](frontend.md) | Architecture: tech stack, directory layering, routing, cross-cutting conventions, pages, providers, PWA, API client |
| [frontend-components.md](frontend-components.md) | Component reference grouped by domain — catalog, files, marketplace, orders, warehouse, forms |
| [frontend-state.md](frontend-state.md) | How state enters and leaves components — URL state hooks, overlays, form hooks, `ObservableForm` |
| [frontend-realtime.md](frontend-realtime.md) | `RealtimeProvider`, subscription hooks, presence, edit-lock and stale-data UI |
| [native-client.md](native-client.md) | Capacitor build — predefined servers, hardware scanner plugin, native caveats |

**Domain specifications**

| File | Contents |
|------|----------|
| [Складские операции](domains/warehouse/README.md) · [Указатель](technical-specification.md) | Приёмка, перемещения, списания и инвентаризация |
| [Заказы](domains/orders/README.md) · [Указатель](orders-specification.md) | Заказы FBS, поставки и отправления FBO, прямые и внешние заказы, сборка и статусы |
| [items-specification.md](items-specification.md) | Catalog items — types, `FullName`, inheritance, tags, images, listing rules |
| [stock-forecast-specification.md](stock-forecast-specification.md) | Прогноз остатков — расчёт «на сколько дней хватит», окно расхода, пороги предупреждения |
| [print-planning-specification.md](print-planning-specification.md) | Планировщик 3D-печати — принтеры, прогоны, выпуск, потребности, таймлайн и задачи оператора |
| [warehouse-gateway-specification.md](warehouse-gateway-specification.md) | Шлюз ESP32-WROOM-32 — подключение к WMS, настройка через UART, поиск и эмуляция принтеров |
| [Аналитика](domains/analytics/README.md) · [Указатель](analytics-specification.md) | Аналитика — сводка по каналам, выплаты маркетплейсов, ABC/XYZ-анализ |
| [Маркетплейсы](domains/marketplaces/README.md) · [Указатель](marketplaces-specification.md) | Ozon, Wildberries, Яндекс Маркет и Avito. Генерация клиентов, доступы, синхронизация складов и карточек |
| [organizations-specification.md](organizations-specification.md) | Организации — компания продавца над аккаунтами маркетплейсов, привязка по ИНН, основа для «Честного знака» |
| [marketplaces-accruals-specification.md](marketplaces-accruals-specification.md) | Accruals sync — Ozon finance accruals by day and the buyout report, Wildberries realization report, rows and categories, link to postings, daily full pass |
| [marketplaces-orders-specification.md](marketplaces-orders-specification.md) | Order sync — FBS & FBO posting discovery, status catch-up, history backfill, order creation, label retrieval, Wildberries assembly tasks |
| [marketplaces-fulfillment-specification.md](marketplaces-fulfillment-specification.md) | Marketplaces around assembly — Ozon, Yandex Market, Wildberries and Avito: unit of order, status normalization, parcels, labels, item exemplars, assembly by WMS (stage 2) |
| [marketplaces-returns-specification.md](marketplaces-returns-specification.md) | Returns sync — Ozon returns list, Wildberries item-returns report, return kinds vs cancellations, compensation pass, link to orders |
| [marketplaces-live-verification.md](marketplaces-live-verification.md) | Сверка спек маркетплейса с боевым кабинетом — правила, маршрут, что проверить у Wildberries и Avito |
| [realtime-specification.md](realtime-specification.md) | Real-time transport — SSE, event schema, watch registry, advisory edit locks |
| [data-files-specification.md](data-files-specification.md) | File storage — upload, storage abstraction, FK attachments, orphan GC, serving rules |
| [assembler-daily-routine.md](assembler-daily-routine.md) | Инструкция сборщика — рабочий день целиком: Ozon, волны отсечек, листик, вечерняя сборка и отгрузка |

## Recipes

Before adding a new piece of a known kind, open its recipe — the project already has a hook, component or
pattern for it, and a neighbouring file is not a reliable template. When no row matches, read the doc file for
that layer (the Docs Index above) before writing code.

**Frontend**

| Adding… | Recipe |
|---------|--------|
| A new component, hook or helper — where it goes | [frontend.md → Directory layering](frontend/architecture.md#directory-layering) |
| A page, a route or a sidebar entry | [frontend-components.md → Nav routes](frontend/navigation.md#nav-routes) — declare it in a `*Config.tsx` and `mainNavBlocks`, not in `App.tsx` |
| A modal, drawer or any overlay | [frontend-state.md → Overlays](frontend-state.md#overlays) — `useBackClosable` / `useDrawerSearchParamsState`, `useRetainedValue` + `onExited` |
| A confirmation dialog | [frontend-components.md → `ConfirmDialog`](frontend/shared.md#confirmdialog) |
| A list table with pagination | [frontend-state.md → `usePaginatedParams`](frontend-state.md#usepaginatedparamsdebouncedparams-debounceddeps-immediateparams-immediatedeps-options), [frontend-components.md → `DataTableContainer`, `LinkTableRow`, `TableRowLoader`](frontend/tables.md) |
| Optional table columns with a saved display preference | [frontend-components.md → `TableColumnsButton` / `useTableColumns`](frontend/tables.md#tablecolumnsbutton--usetablecolumns) |
| A table that must work on a phone | [frontend.md → Таблицы на узких экранах](frontend/conventions.md#таблицы-на-узких-экранах) |
| Status tabs with counts on a document list | [frontend-components.md → `StatusTabs`](frontend/lists.md#statustabs), [backend-patterns.md → `PaginatedWithMeta`](backend-patterns.md#paginatedwithmetat-tmeta) |
| Filters or any state kept in the URL | [frontend-state.md → URL State Hooks](frontend-state.md#url-state-hooks), [frontend-components.md → `FiltersBar`](frontend/lists.md#filtersbar) |
| A detail page with tabs | [frontend-state.md → Tabbed detail pages](frontend-state.md#tabbed-detail-pages) |
| Row selection and bulk actions | [frontend-state.md → `useSelectedItems`](frontend-state.md#useselecteditemsgetid-freshitems), [frontend-components.md → `BulkBar`](frontend/lists.md#bulkbar) |
| A form | [frontend-state.md → Form Hooks](frontend-state.md#form-hooks), [frontend-components.md → Forms](frontend/forms.md#forms) |
| A permission check in the UI | [frontend.md → Checking permissions](frontend/architecture.md#checking-permissions) |
| Query invalidation after a mutation | [frontend.md → Invalidating by operation](frontend/conventions.md#invalidating-by-operation) |
| A query error for a whole page | [frontend-components.md → `QueryErrorHandler`](frontend/shared.md#queryerrorhandler) |
| An error shown inside a page section | [frontend.md → Inline error branches](frontend/conventions.md#inline-error-branches) |
| A loading overlay | [frontend-components.md → `LoadingOverlay`](frontend/loading.md#loadingoverlay) |
| A date without time | [frontend.md → Date-only values](frontend/conventions.md#date-only-values) |
| A count with a Russian noun | [frontend.md → `pluralUtils`](frontend/conventions.md#pluralutils) |
| A file download | [frontend.md → Downloading a generated file](frontend/conventions.md#downloading-a-generated-file) |
| A printable paper sheet (table filled in by hand) | [frontend.md → Paper sheets — `PrintTablePage`](frontend/pages.md#paper-sheets--printtablepage) |
| A copyable value, or text that acts on click | [frontend-components.md → `HoverActionLink`](frontend/shared.md#hoveractionlink), [`CopyableText`](frontend/shared.md#copyabletext) |
| A chip color | [frontend.md → Chip colors](frontend/theme.md#chip-colors) |
| Memoization, MobX or `watch()` in a component | [frontend.md → React Compiler](frontend/architecture.md#react-compiler) |
| Live updates, presence or an edit lock | [frontend-realtime.md](frontend-realtime.md) |

**Backend**

| Adding… | Recipe |
|---------|--------|
| A controller action, or logic several actions share | [backend-patterns.md → Shared controller logic lives in a service](backend-patterns.md#shared-controller-logic-lives-in-a-service) |
| Request validation | [validation.md → How Validation Works](validation.md#how-validation-works) |
| An error returned from a controller | [errors.md → Controller Helpers](errors.md#controller-helpers) |
| A new error code | [errors.md → Where the codes are documented](errors.md#where-the-codes-are-documented) |
| Text search over a list | [backend-patterns.md → Search](backend-patterns.md#search-with-wherematchessearch--projectable) |
| An entity type in the global search | [backend-patterns.md → Global search](backend-patterns.md#global-search--globalsearchservice) |
| A field inherited from a parent entity | [backend-patterns.md → Inheritable fields](backend-patterns.md#inheritable-fields-with-projectable) |
| Saving a nested list from a request | [backend-patterns.md → `IListUpdater`](backend-patterns.md#updating-related-entity-lists-with-ilistupdater) |
| A query loading several collections | [backend-patterns.md → Splitting mode](backend-patterns.md#a-query-loading-more-than-one-collection-picks-its-splitting-mode) |
| A paginated list with extra totals | [backend-patterns.md → `PaginatedWithMeta`](backend-patterns.md#paginatedwithmetat-tmeta) |
| Several aggregates over one table | [backend-patterns.md → `Concat` into `UNION ALL`](backend-patterns.md#many-aggregates-over-one-table-concat-into-a-single-union-all) |
| A mutating endpoint or service method on a document, marketplace account or organization | [backend-patterns.md → Entity locks](backend-patterns.md#entity-locks-locksentityt-transactional-ientitylockservice) |
| An invariant spanning a whole table | [backend-patterns.md → `pg_advisory_xact_lock`](backend-patterns.md#table-wide-invariants-pg_advisory_xact_lock-not-a-retry) |
| A counter row | [backend-patterns.md → Counter rows](backend-patterns.md#counter-rows-unique-index--xmin--replay) |
| A background job | [backend-patterns.md → Background work](backend-patterns.md#background-work-queue--worker--advisory-lock) |
| A file attachment point | [backend-patterns.md → File attachments](backend-patterns.md#file-attachments-adding-a-new-attachment-point) |
| An enum | [backend-patterns.md → Enums](backend-patterns.md#enums-pinned-values-free-ordering) |
| An access rule for an entity | [backend-patterns.md → Access rules](backend-patterns.md#access-rules-one-predicate-per-entity-type), [permissions.md → Adding a rule for a new entity](permissions.md#adding-a-rule-for-a-new-entity) |
| A permission | [permissions.md → Adding a New Permission](permissions.md#adding-a-new-permission) |
| Audit tracking for a mutation | [entity-audit-log.md → Adding Changelog to a New Method](entity-audit-log.md#adding-changelog-to-a-new-method) |

## Local Dev Setup

The server test project also has PostgreSQL integration tests for refresh rotation and lost-response recovery.
Set `PW_TEST_POSTGRES` to a local connection string with permission to create databases to enable them;
without it those tests are skipped. Each run creates and drops a uniquely named `pw_token_test_*` database.

### Prerequisites

- .NET 10 SDK
- Node.js 20+
- PostgreSQL (local or via Docker)

### Environment Variables (required before first run)

Copy `.env.example` to `.env` at the repo root and fill in values:

```
cp .env.example .env
```

| Variable | Description | Default |
|----------|-------------|---------|
| `POSTGRES_PASSWORD` | PostgreSQL password | — |
| `Jwt__SecretKey` | JWT signing key (min 32 chars) | — |
| `Seed__AdminPassword` | Initial admin account password | — |
| `Seed__AdminUsername` | Initial admin account username | `admin` |

### Run Backend

```
cd src/ProjectWarehouse.Server
dotnet run
```

API: `https://localhost:7095`  
Scalar UI (dev only): `https://localhost:7095/scalar` — authenticated out of the box with the
[dev API token](api.md#dev-api-token), which scripts can use too

### Run Frontend

```
cd src/projectwarehouse.client
npm install
npm run dev
```

Dev server: `http://localhost:5173`  
Vite proxies `/api/*`, `/openapi/*`, `/scalar/*` → `https://localhost:7095`.

### Run Telemetry (optional)

```
docker compose --profile telemetry up -d
```

Raises the OTLP collector (`4317` for the backend over gRPC, `4318` for the frontend's OTLP/HTTP proxied
through `/api/telemetry`) and the Aspire Dashboard on `http://localhost:18888`; the backend started by
`dotnet run` exports traces and logs into it. The profile keeps both containers out of a plain
`docker compose up`. To run without them, set `Observability__OtlpEndpoint=none` and
`Observability__OtlpHttpEndpoint=none` — that switches the export off instead of leaving it to time out. See
[observability-specification.md](observability-specification.md).

### First Login

Use the credentials set in `Seed:AdminPassword`. The admin user is seeded on startup with all permissions.

## Docker-образ сервера

[Dockerfile](../src/ProjectWarehouse.Server/Dockerfile) выбирает нативные библиотеки для целевой
архитектуры Linux по `TARGETARCH`. Для `linux/amd64` используются файлы из `linux-x64`.
В образе каталог `/app/runtimes` занимает отдельный слой, который можно переиспользовать
между релизами с тем же набором нативных библиотек.

Управляемые DLL из пакетов NuGet и их языковые ресурсы лежат в отдельном слое.
Они сохраняют относительные пути в `/app`, заданные публикацией .NET.
Сборки проекта, манифест зависимостей и фронтенд входят в слой приложения.

## Licence note

Image resizing uses **NetVips** (MIT) over libvips (LGPL-2.1, dynamically linked via `NetVips.Native`).
The 3D printer and nozzle icons come from [Pictogrammers Material Design Icons](https://pictogrammers.com/library/mdi/category/printer/) (Apache-2.0) via `@mdi/js`.
