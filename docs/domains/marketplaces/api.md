# API, права и журнал изменений

[Карта маркетплейсов](README.md)

## API

Префикс — `api/integrations/marketplaces`. Ответы, пагинация и ошибки — по общим правилам проекта (`Paginated<T>`, `AppProblemDetails`).

| Метод | Путь | Право | Назначение |
|-------|------|-------|------------|
| `GET` | `/accounts` | `integrations.view` | Список аккаунтов (пагинация, поиск) |
| `GET` | `/accounts/short` | авторизация | `id`, `type`, `name`, `isActive`: Ozon, затем Wildberries, внутри площадки по имени (тот же порядок на фронте даёт `compareMarketplaceAccounts`), опциональный фильтр `type`. Сознательно **не** за `integrations.view`: фильтры списков заказов FBS/FBO показывают имена аккаунтов пользователю, у которого прав на интеграции нет |
| `GET` | `/accounts/{id}` | `integrations.view` | Аккаунт с агрегатами (складов, карточек, несопоставленных) |
| `POST` | `/accounts` | `integrations.edit` | Создание аккаунта |
| `PUT` | `/accounts/{id}` | `integrations.edit` | Изменение (пустой `apiKey` — не менять ключ) |
| `DELETE` | `/accounts/{id}` | `integrations.edit` | Удаление аккаунта со складами и карточками |
| `PUT` | `/accounts/{id}/organization` | `organizations.edit` | Ручная привязка к организации `{ organizationId }`; `null` — вернуть привязку по ИНН |
| `POST` | `/accounts/{id}/test-connection` | `integrations.edit` | Проверка учётных данных без сохранения |
| `POST` | `/accounts/{id}/sync` | `integrations.sync` | Запуск синхронизации, тело `{ scope }` → `202` + `syncRunId` |
| `GET` | `/accounts/{id}/sync-runs` | `integrations.view` | История запусков, новые по `QueuedAt` сверху |
| `GET` | `/accounts/{id}/warehouses` | `integrations.view` | Склады маркетплейса |
| `PUT` | `/warehouses/{id}/mapping` | `integrations.map` | Привязка склада, `{ warehouseId }`, `null` — снять |
| `GET` | `/accounts/{id}/cards` | `integrations.view` | Карточки (поиск, `catalogItemIds` — привязанные к любой из позиций, `mappingState` = `all`/`unmapped`/`mapped`/`archivedItem`, `isArchived`, `includeArchived`) |
| `PUT` | `/cards/{id}/mapping` | `integrations.map` | Привязка карточки, `{ catalogItemId, isMarkedArchived }`, `catalogItemId: null` — снять привязку |
| `POST` | `/accounts/{id}/cards/create-catalog-items` | `integrations.map` и `catalog.edit` | Создание и ручная привязка позиций одной транзакцией. Каждая строка `items` содержит `cardId`, `type`, `name`, `article` и необязательный `barcode`. При успехе ответ `204` |
| `POST` | `/accounts/cards/auto-map` | `integrations.map` | Автосопоставление по нескольким аккаунтам с режимами перезаписи и пробным прогоном (см. «Ручной запуск») |
| `GET` | `/auto-map-rules` | `integrations.view` | Правила автосопоставления в порядке применения (`priority` по убыванию), без пагинации; `searchString` ищет по значению правила, имени и артикулу товара |
| `POST` | `/auto-map-rules` | `integrations.map` | Создание правила |
| `PUT` | `/auto-map-rules/{id}` | `integrations.map` | Изменение правила |
| `DELETE` | `/auto-map-rules/{id}` | `integrations.map` | Удаление правила, `204`. Сопоставленные им карточки сохраняют привязку |
| `GET` | `/accounts/unmapped-count` | `integrations.view` | `{ count }` несопоставленных карточек по всем активным аккаунтам — источник данных для бейджа в сайдбаре |
| `GET` | `/accounts/order-sync-targets` | `integrations.sync` | Аккаунты, доступные для синхронизации заказов, — источник данных для модалки |
| `POST` | `/accounts/sync-orders` | `integrations.sync` | Запуск синхронизации заказов по нескольким аккаунтам, тело `{ accountIds }` → `202` |
| `GET` | `/sync-runs` | `integrations.view` | Прогоны по списку идентификаторов, `?ids=` — один опрос на всю модалку |

В списке карточек `isArchived=true` выбирает архивные карточки, а `isArchived=false` — активные. Без `isArchived` выдаются активные карточки, а с `includeArchived=true` — карточки обоих состояний. Поле `meta.unmapped` показывает число карточек без привязки на всех страницах с учётом фильтров.

Этикетки живут в контроллере заказов, а не интеграций, — они запрашиваются из списка заказов и скоупятся по складу вместе с остальными операциями над заказами:

| Метод | Путь | Право | Назначение |
|-------|------|-------|------------|
| `POST` | `api/orders/labels` | `orders.view` / `orders.view_assigned` | Склеенный PDF этикеток по `{ orderIds, grouping }` |

### Права

Семейство `Integrations.*` (`view` / `edit` / `map` / `sync`) и обоснование разделения — в [permissions.md](../../permissions.md). Ниже только то, что специфично для этого модуля.

> **`integrations.sync` — только запуск синхронизаций** (`POST /accounts/{id}/sync`, `POST /accounts/sync-orders` и питающий модалку `GET /accounts/order-sync-targets`). Ручная привязка складов и карточек и автосопоставление остаются за `integrations.map`: оператор, запускающий импорт заказов, не должен попутно получать право перевешивать карточки.

> **`integrations.map` выдаётся в связке с `catalog.view` и `warehouses.view`.** Ячейки привязки — это переиспользуемые `CatalogItemsSelect` и `WarehousesSelect`, которые ходят в `/api/catalog/for-select` и `/api/warehouses/for-select`. Без этих двух прав выпадашки получают `403`, и экраны привязки неработоспособны. Расширять авторизацию чужих контроллеров ради интеграций сочтено неоправданным.

> **Ограничение:** права модуля интеграций **не** имеют `_assigned`-вариантов. Аккаунт маркетплейса относится к магазину целиком, а не к конкретному складу, поэтому скоупинг по `AssignedWarehouses` здесь бессмысленен.

### Коды ошибок

Секция маркетплейсов в `Infrastructure/ErrorCode.cs`:

| Код | HTTP | Когда |
|-----|------|-------|
| `marketplaceAccountNotFound` | 404 | Аккаунт не найден |
| `marketplaceCredentialsInvalid` | 422 | Маркетплейс отверг учётные данные (`Client-Id`/`Api-Key` Ozon, токен WB) |
| `marketplaceCredentialsUnreadable` | 422 | Не удалось расшифровать сохранённый ключ |
| `marketplaceClientIdRequired` | 422 | Провайдер требует `ClientId`, а он не передан |
| `marketplaceApiError` | 502 | Маркетплейс вернул ошибку или недоступен |
| `marketplaceSyncAlreadyRunning` | 409 | По аккаунту уже идёт синхронизация |
| `marketplaceCardMappingTypeNotAllowed` | 422 | Попытка привязать карточку к `ProductGroup` |
| `marketplaceCardAlreadyMapped` | 422 | При создании позиции у карточки уже есть привязка. Ошибка относится к `items[i].cardId` |
| `marketplaceCardMappingArchivedItem` | 422 | Целевая позиция каталога в архиве |
| `marketplaceSyncInterrupted` | — | Запуск прерван остановкой приложения; проставляется реконсиляцией при старте, наружу по HTTP не отдаётся |
| `marketplaceWarehouseNotFound` | 404 | Склад маркетплейса не найден |
| `marketplaceCardNotFound` | 404 | Карточка маркетплейса не найдена |
| `marketplaceOrdersNotSupported` | 422 | Провайдер аккаунта не объявил `Orders` |
| `marketplaceAccrualsNotSupported` | — | Явный `Accruals` по провайдеру без `Accruals`; только в ошибке прогона |
| `marketplaceAccountHasOrders` | 409 | Удаление аккаунта, по которому импортированы заказы |
| `marketplaceAccountInactive` | — | Аккаунт отключён; только в `failedItems` у `sync-orders` |
| `marketplaceLabelNotReady` | 409 | Площадка ещё не сформировала этикетки; `args.postingNumbers` — по каким, `args.count` — сколько |
| `marketplaceOrderNotFromMarketplace` | 422 | Запрошена этикетка для заказа без `MarketplaceOrder` |
| `marketplaceOrderNotAwaitingDeliver` | 422 | Запрошена этикетка для отправления без сохранённой этикетки и не в статусе `awaiting_deliver`; `args.postingNumbers` — по каким |
| `marketplaceOrderCardNotMapped` | — | Заказ пропущен: товар без привязки к каталогу. Только в `SkippedOrders`, наружу по HTTP не отдаётся |
| `marketplaceOrderWarehouseNotMapped` | — | Заказ пропущен: склад отправления не привязан к складу WMS. Только в `SkippedOrders` |

Коды этой секции персистятся **числом** в jsonb-колонках `Error`, `LastSyncError` и `SkippedOrders`, поэтому их значения запиннены — см. [«Enums: pinned values, free ordering»](../../backend-patterns.md#enums-pinned-values-free-ordering).

`args.count` у `marketplaceLabelNotReady` дублирует длину `postingNumbers` намеренно: клиентский `interpolateArgs` подставляет скаляр, а массив не склоняется.

### Changelog

`AppEntityType` несёт `MarketplaceAccount = 9`, `MarketplaceCard = 10`, `MarketplaceAutoMapRule = 15` и `MarketplaceAutoMapRules = 16`. Номера проставлены явно и **не перенумеровываются** — enum персистится в `ChangeLogEntry.EntityType` как `int`, и смена номера молча переинтерпретировала бы все существующие записи журнала.

| Действие | `action` | `actionData` |
|----------|----------|--------------|
| Создание аккаунта | `account.created` | `{ marketplace }` |
| Изменение аккаунта | `account.updated` | `{ marketplace }` |
| Ротация ключа | `account.key_rotated` | `{ marketplace }` — без значений ключа |
| Удаление аккаунта | `account.deleted` | `{ marketplace }` |
| Смена организации вручную | `account.organization_set` | `{ marketplace }` |
| Итог синхронизации | `sync.finished` | `{ syncRunId, scope, status, cardsCreated, cardsArchived, autoMapped, ordersCreated, ordersUpdated, ordersSkipped }` |
| Ручная привязка карточки | `mapping.set` | `{ catalogItemId, source: "manual" }` |
| Снятие привязки | `mapping.cleared` | — |
| Автосопоставление | `mapping.auto` | `{ matched, cleared, overwriteAuto, overwriteManual, clearUnmatched }` |
| Создание правила | `rule.created` | — |
| Изменение правила | `rule.updated` | — |
| Удаление правила | `rule.deleted` | — |

**Записи `sync.started` нет.** `AbstractChangeLogService` пишет запись только при непустом диффе `before`/`after`, а старт синхронизации сам по себе состояние аккаунта не меняет — запись либо не создалась бы вовсе, либо пришлось бы подделывать тип `Added`. Факт запуска и так виден в `MarketplaceSyncRun` со статусом `Running`, который создаётся и коммитится сразу; в журнал попадает итог. По той же причине `mapping.auto` пишется дифом `MarketplaceCardMappingsSnapshot` по изменившимся карточкам — прогон, ничего не изменивший, записи не создаёт.

Фоновая синхронизация выполняется без пользователя — `ChangeLogEntry.UserId` остаётся `null`, что схема допускает.

`MarketplaceAccount`, `MarketplaceCard` и `MarketplaceAutoMapRule` используются **только** как `ChangeLogEntry.EntityType`: ни у карточки, ни у отдельного правила нет собственной страницы, а маппингов `MarketplaceCard → AppEntity` и `MarketplaceAutoMapRule → AppEntity` в `AppMapperProfile` нет вовсе. `MarketplaceAutoMapRules` в журнал не пишется вовсе — это адрес набора правил целиком, по нему берётся блокировка страницы и рассылается `entityChanged`. `MarketplaceOrder` своего значения не получает — на бэкенде он отображается в `AppEntityType.Order`.

**Заказы, созданные синхронизацией, в changelog не пишутся** — по тому же правилу «синхронизация не пишет в журнал». Прогон на сотню заказов затопил бы журнал сотней записей `Added`, не несущих информации сверх той, что уже есть в `sync.finished` и в самих заказах. Получение этикетки тоже не логируется: это чтение с площадки, а не изменение заказа.
