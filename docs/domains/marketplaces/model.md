# Учётные данные и модель данных

[Карта маркетплейсов](README.md)

## Хранение учётных данных

### Шифрование

`Api-Key` шифруется через ASP.NET Core Data Protection и хранится в БД шифротекстом.

```
services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(options.KeyRingPath))
    .SetApplicationName("ProjectWarehouse");
```

Кольцо ключей монтируется томом в `docker-compose` (`/keys`). В `Dockerfile` каталог создаётся и передаётся `$APP_UID` **до** переключения пользователя — иначе том монтируется root-owned и приложение не может писать кольцо.

Утрата тома означает невозможность расшифровать сохранённые ключи — их придётся ввести заново; на этот случай `MarketplaceAccount.ApiKeyProtected` расшифровывается лениво. Отдельного статуса `CredentialsUnreadable` **нет**: `TryUnprotect` возвращает `false`, вызывающий ставит `LastSyncStatus = Failed` и `LastSyncError` с кодом `marketplaceCredentialsUnreadable`, а эндпоинт детали аккаунта отдаёт вычисляемый флаг `credentialsUnreadable` (дешёвая проба при каждом чтении, в БД не хранится). Наружу это `422`, а не `500`.

Шифрование выполняет отдельный сервис, **не** `ValueConverter`:

```
IMarketplaceCredentialProtector
  string Protect(string plain)
  string Unprotect(string protectedValue)
  bool TryUnprotect(string protectedValue, out string plain)
```

Причина отказа от `ValueConverter`: конвертер расшифровывал бы ключ при каждом чтении сущности, включая листинги, и открытый ключ оказывался бы в памяти там, где он не нужен. Явный сервис даёт единственную точку, где ключ становится открытым, — момент вызова провайдера.

### Правила обращения с ключом

- `MarketplaceAccountDto` **не содержит поля ключа** — физически нечему протечь наружу. Отдаётся только `apiKeyLast4` (хвост ключа, маску `••••1234` рисует клиент) и `apiKeyUpdatedAt`.
- В запросах создания/обновления `apiKey` — write-only. Пустое или отсутствующее значение при обновлении означает «оставить текущий».
- Ключ никогда не попадает в логи. `OzonApiException` при логировании чистится от заголовков запроса.
- В changelog пишется только факт ротации ключа (`action: "account.key_rotated"`) — без значений, ни старого, ни нового.

---

## Модель данных

### Аккаунт маркетплейса (`MarketplaceAccount`)

```
MarketplaceAccount : IHasIdentity
├── Id                    — Guid
├── Type                  — MarketplaceType (Ozon | Wildberries)
├── Name                  — string, название магазина по данным маркетплейса (заполняется синхронизацией)
├── ShortName             — string? (≤ 32), короткое название для этикеток, вводит оператор
├── IsActive              — bool, выключенный аккаунт не синхронизируется
├── ExternalClientId      — string?, Client-Id Ozon (для WB не заполняется)
├── CompanyLegalName      — string?, наименование юрлица  ─┐
├── Inn                   — string?                        │ реквизиты продавца,
├── Ogrn                  — string?                        │ заполняются синхронизацией
├── OwnershipForm         — string?, форма собственности   ─┘
├── OrganizationId        — Guid? → Organization (Restrict)
├── IsOrganizationLinkedManually — bool, привязку выбрал оператор; синхронизация её не трогает
├── ApiKeyProtected       — string, шифротекст
├── ApiKeyLast4           — string, хвост ключа для маски
├── ApiKeyUpdatedAt       — DateTime?
├── SyncIntervalMinutes   — int, периодичность фоновой синхронизации
├── LastSyncAt            — DateTime?
├── LastSyncStatus        — MarketplaceSyncStatus?
├── LastSyncError         — AppFieldError? (jsonb)
├── FboPostingsSyncedAt   — DateTime?, докуда дочитан фоновый импорт отправлений FBO
├── FbsPostingsSyncedAt   — DateTime?, докуда дочитаны смены статусов FBS-отправлений мимо склада
├── ReturnsSyncedAt       — DateTime?, докуда дочитан поток изменений возвратов
├── AccrualsSyncedAt      — DateTime?, когда последний раз читались начисления
├── AccrualsFullPassAt    — DateTime?, когда начисления последний раз перечитывались за весь нахлёст
├── CreatedAt             — DateTime
├── CreatedById           — Guid? → ApplicationUser (SetNull)
├── Warehouses            — MarketplaceWarehouse[]
├── Cards                 — MarketplaceCard[]
└── SyncRuns              — MarketplaceSyncRun[]

[Projectable] SearchString => Name + " " + ShortName + " " + ExternalClientId + " " + CompanyLegalName + " " + Inn
```

**Название аккаунта руками не вводится.** Ни `POST /accounts`, ни `PUT /accounts/{id}` поля `name` не принимают: его источник — `company.name` из `/v1/seller/info`, и каждая синхронизация его перезаписывает. Между созданием аккаунта и первым успешным запуском в поле лежит заглушка вида `Ozon ••••1234` (тип маркетплейса + маска ключа) — аккаунт обязан быть отображаемым в списке сразу. Пустое имя от маркетплейса заглушку не затирает.

**Короткое название — наоборот, только ручное.** `ShortName` принимают `POST` и `PUT /accounts`, синхронизация его не трогает. Пустая строка или пробелы сохраняются как `null`. Нужно оно для этикеток: полное `Name` из `/v1/seller/info` — это часто юрлицо целиком, и в угол этикетки оно не помещается. Когда `ShortName` не задан, на этикетку идёт `Name`.

### Склад маркетплейса (`MarketplaceWarehouse`)

```
MarketplaceWarehouse : IHasIdentity
├── Id                    — Guid
├── MarketplaceAccountId  — Guid → MarketplaceAccount (Cascade)
├── ExternalId            — string, warehouse_id маркетплейса
├── Name                  — string
├── Kind                  — MarketplaceWarehouseKind (Fbs | Rfbs | Express | Fbo | Unknown)
├── Status                — MarketplaceWarehouseStatus (Active | Inactive | Unavailable)
├── ExternalStatus        — string?, статус площадки как есть, только для диагностики
├── Address               — string?
├── IsArchived            — bool, склад исчез из выдачи API
├── WarehouseId           — Guid? → Warehouse (Restrict) — привязка к складу WMS
└── SyncedAt              — DateTime

Уникальный индекс: (MarketplaceAccountId, ExternalId)
Индекс: (WarehouseId)
```

`Kind` выводится из флагов Ozon: `is_express` → `Express`, `is_rfbs` → `Rfbs`, иначе `Fbs`.

**Кратность привязки — N:1.** Несколько складов маркетплейса могут указывать на один `Warehouse` WMS: у продавца бывает несколько складов в кабинете Ozon, физически стоящих на одном складе. Обратное направление (один склад маркетплейса на несколько `Warehouse`) запрещено самим полем — оно скалярное.

> **Ограничение:** N:1 безопасна на чтение, но при выгрузке остатков даст оверселлинг — один и тот же остаток уйдёт на каждый привязанный склад Ozon. Разбирается на этапе выгрузки остатков, не сейчас.

### Карточка маркетплейса (`MarketplaceCard`)

```
MarketplaceCard : IHasIdentity
├── Id                    — Guid
├── MarketplaceAccountId  — Guid → MarketplaceAccount (Cascade)
├── ExternalId            — string, product_id
├── Sku                   — string?, SKU маркетплейса
├── OfferId               — string, артикул продавца
├── Name                  — string
├── Barcodes              — jsonb string[]
├── PrimaryImageUrl       — string?
├── Price                 — decimal?
├── CurrencyCode          — string?
├── IsArchived            — bool, удалена на стороне маркетплейса — ставит синхронизация
├── IsMarkedArchived      — bool, вручную помечена неиспользуемой со стороны WMS — синхронизация не трогает
├── CatalogItemId         — Guid? → CatalogItem (Restrict) — привязка к каталогу WMS
├── MappingSource         — MarketplaceMappingSource? (Manual | AutoOfferId | AutoBarcode | Rule)
├── MappedAt              — DateTime?
└── SyncedAt              — DateTime

Уникальный индекс: (MarketplaceAccountId, ExternalId)
Индексы: (MarketplaceAccountId, OfferId), (CatalogItemId)

[Projectable] SearchString => Name + " " + OfferId + " " + ExternalId + " " + Sku
[Projectable] EffectiveIsArchived => IsArchived || IsMarkedArchived
```

`EffectiveIsArchived` — то, что фактически используется при фильтрации карточек (списки, счётчики немаппленных, кандидаты автосопоставления): карточка исключается из «активных», если архивна на маркетплейсе **или** помечена неиспользуемой в WMS.

**Сырой ответ маркетплейса не сохраняется.** Хранить `jsonb` с полным объектом карточки на десятках тысяч строк — заметный рост таблицы ради редких разборов инцидентов. Провайдер отображает ответ в `ExternalCard` и выбрасывает остальное; если в будущем понадобится новое поле — оно добавляется колонкой и заполняется следующей полной синхронизацией, которая и так идёт по расписанию.

### Заказ маркетплейса (`MarketplaceOrder`)

Расширение заказа WMS данными площадки. Отдельной страницы и списка у сущности нет — она всегда читается вместе с `Order` и инлайнится в его DTO.

```
MarketplaceOrder
├── OrderId               — Guid → Order (Cascade), одновременно первичный ключ
├── MarketplaceAccountId  — Guid → MarketplaceAccount (Restrict)
├── PostingNumber         — string, номер отправления
├── ExternalOrderNumber   — string?, номер заказа площадки, к которому относится отправление
├── Rid                   — string?, rid задания WB = srid строк финансового отчёта; раз записанный, не стирается
├── Status                — MarketplaceOrderStatus, нормализованный статус
├── DeliveredAt           — DateTime?, когда синхронизация впервые увидела Delivered; у пришедших доставленными — день продажи из журнала начислений
├── CancelledAt           — DateTime?, когда синхронизация впервые увидела Cancelled
├── RawStatus             — string?, статус площадки как есть  ─┐ только диагностика
├── RawSubstatus          — string?, подстатус как есть         ─┘
├── CancelledAfterAssembly — bool?, null пока отправление живо; true — отменено после сборки
├── CancellationType      — MarketplaceCancellationType?, нормализованный инициатор отмены
├── RawCancellationType   — string?, тип отмены как есть — только диагностика
├── CancelReason          — string?, причина словами площадки
├── CancelReasonCategory  — MarketplaceLossReason?, нормализованная причина
├── RawCancelReasonCode   — string?, код причины площадки — только диагностика
├── ShipmentDate          — DateTime?, до какого времени собрать
├── InProcessAt           — DateTime?, начало обработки на площадке
├── DeliveringAt          — DateTime?, передача в доставку; сохраняется после отмены
├── ShipmentDateWithoutDelay — DateTime?, рекомендованное время отгрузки
├── DeliveryDateBegin/End — DateTime?, плановый слот доставки покупателю
├── TrackingNumber        — string?
├── DeliveryMethodName    — string?
├── WarehouseExternalId   — string?, warehouse_id площадки, с которого едет отправление; у FBO null
├── MultiBoxQty           — int
├── LabelBarcode          — string?, номер с этикетки: scanit Ozon или номер стикера WB (partA + partB); раз записанный, не стирается
├── StatusSyncedAt        — DateTime, когда последний раз сверялся статус
├── SyncedAt              — DateTime
└── Parcels[]             — грузоместа, не меньше одного; этикетка живёт на них

Уникальный индекс: (MarketplaceAccountId, PostingNumber)
Индексы: (MarketplaceAccountId, Status), (MarketplaceAccountId, WarehouseExternalId), (MarketplaceAccountId, Rid)
```

**Первичный ключ общий с `Order` (shared primary key).** Связь строго 1:1, отдельный `Guid Id` не нужен ни для чего: сущность не адресуется по HTTP и не появляется ни в одном списке. `IHasIdentity` она **не реализует** — интерфейс подразумевает самостоятельный объект с changelog-историей, а история изменений здесь ведётся на `Order`.

**Почему выделенная сущность, а не поля на `Order`.** Полей четырнадцать, и у прямых заказов все они `null` — `Order` обслуживает три типа заказов и обрастать площадочными атрибутами не должен. Решающий довод другой: чтобы сходить за этикеткой, нужно знать, **чьими ключами** идти, а места под `MarketplaceAccountId` в домене заказов не было вовсе.

**Номер отправления хранится только здесь.** Отдельное строковое поле на `Order` дублировало бы `PostingNumber`, а два источника одного и того же номера рано или поздно разъедутся. Следствия:

- `Order.SearchString` становится `Number + " " + Notes + " " + MarketplaceOrder.PostingNumber` — поиск по номеру отправления сохраняется ценой `LEFT JOIN`;
- `MarketplaceOrder` попадает в `Include`/`ProjectTo` заказа, а `MarketplaceOrderId` уходит из `OrderDto` и `OrderListItemDto`, уступая место вложенному `MarketplaceOrderDto`;
- **FBO, когда до него дойдут руки, обязан ездить через ту же сущность** — другого места под номер отправления в домене не осталось. Это плюс: одна точка на обе схемы.

**`OrderMarketplaceItem.MarketplaceCardId` — настоящий FK** `Guid? → MarketplaceCard (Restrict)`, а не строковая внешняя ссылка. Довод в пользу строки — «заказ может приехать с карточкой, которой ещё нет в WMS» — снимается правилом [«заказ с непривязанным товаром не синхронизируется»](../../marketplaces-orders-specification.md#непривязанные-товары-и-склады): к моменту создания заказа карточка гарантированно существует и привязана к каталогу. Строка вдобавок неоднозначна — `ExternalId` уникален только в рамках аккаунта.

### Грузоместо (`MarketplaceParcel`)

Физическое место отправления, которое уедет с отдельной этикеткой площадки. Что «место» означает у каждой площадки и чем оно отличается от коробки WMS — в [marketplaces-fulfillment-specification.md](../../marketplaces-fulfillment-specification.md#грузоместа).

```
MarketplaceParcel
├── Id                    — Guid
├── MarketplaceOrderId    — Guid → MarketplaceOrder (Cascade)
├── Index                 — int, номер места в отправлении с 1; всего мест — их число у отправления
├── ExternalId            — string?, идентификатор места на площадке (YM boxId); у Ozon null
├── Barcode               — string?, штрихкод места с этикетки (YM fulfilmentId); у Ozon null
├── OrderBoxId            — Guid? → OrderBox (SetNull), коробка WMS, с которой место совпадает
├── LabelFileId           — Guid? → DataFile (Restrict), этикетка без нанесённых артикулов
├── LabelFetchedAt        — DateTime?
├── LabelKind             — LabelKind?, формат этикетки (угол для артикулов); null — не опознан, определяется при печати
├── LabelError            — AppFieldError? (jsonb)
└── Items[]               — MarketplaceParcelItem, содержимое места; пусто — место совпадает с отправлением целиком

MarketplaceParcelItem
├── MarketplaceParcelId     — Guid → MarketplaceParcel (Cascade)
├── OrderMarketplaceItemId  — Guid → OrderMarketplaceItem (Cascade)
├── Quantity                — int?, сколько штук позиции в месте
└── PartIndex / PartCount   — int?, место — часть PartIndex из PartCount одной штуки

Уникальный индекс: (MarketplaceOrderId, Index)
Индекс: (LabelFetchedAt) — для сборщика кеша этикеток
Ключ MarketplaceParcelItem: (MarketplaceParcelId, OrderMarketplaceItemId) — позиция лежит в месте одной строкой
```

В строке содержимого заполнено либо `Quantity`, либо пара `PartIndex` / `PartCount`: целые штуки и часть одной штуки в одном месте не смешиваются — так устроен Yandex Market, и так же ляжет многокоробочный товар Ozon.

**Место заводится у каждого `MarketplaceOrder`**, включая внешние и FBO: печать спрашивает про места, не разбирая, чей заказ и бывает ли у него этикетка. Отправление Ozon — всегда одно место без содержимого.

**`Id` свой, а не общий ключ, как у `MarketplaceOrder`.** Мест у отправления несколько, и номер места ключом не годится: у YM раскладку можно перестроить до `READY_TO_SHIP`, и места пересоздаются.

**`OrderBoxId` — `SetNull`.** Коробку WMS сборщик может удалить, а место площадки от этого не исчезает — пропадает только совпадение.

### Запуск синхронизации (`MarketplaceSyncRun`)

```
MarketplaceSyncRun : IHasIdentity
├── Id                    — Guid
├── MarketplaceAccountId  — Guid → MarketplaceAccount (Cascade)
├── Scope                 — MarketplaceSyncScope (Warehouses | Cards | Orders | OrdersBackground | OrdersBackfill | Accruals | All)
├── Status                — MarketplaceSyncStatus (Running | Success | Failed | Canceled)
├── QueuedAt              — DateTime   — постановка в очередь
├── StartedAt             — DateTime?  — воркер взял запуск в работу; null, пока ждёт в очереди
├── FinishedAt            — DateTime?
├── TriggeredById         — Guid? → ApplicationUser (SetNull); null = фоновый запуск
├── BackfillSince         — DateTime? ─┐ период импорта истории; заполнены
├── BackfillTo            — DateTime? ─┘ только при Scope = OrdersBackfill
├── WarehousesProcessed   — int
├── CardsProcessed        — int
├── CardsCreated          — int
├── CardsUpdated          — int
├── CardsArchived         — int
├── AutoMapped            — int
├── OrdersProcessed       — int  ─┐
├── OrdersCreated         — int   │ заполняются при Scope = Orders,
├── OrdersUpdated         — int   │ OrdersBackground и OrdersBackfill
├── OrdersConfirmed       — int   │ черновики FBS, переведённые в работу; только Scope = Orders
├── OrdersSkipped         — int  ─┘
├── ReturnsProcessed      — int  ─┐ заполняются там же, где заказы, если провайдер
├── ReturnsCreated        — int   │ объявил Returns; см. marketplaces-returns-specification.md
├── ReturnsUpdated        — int  ─┘
├── AccrualsProcessed     — int  ─┐ Scope = Accruals, All и OrdersBackfill, если провайдер
├── AccrualsCreated       — int   │ объявил Accruals; см. marketplaces-accruals-specification.md
├── AccrualsUpdated       — int  ─┘
├── SkippedOrders         — jsonb SkippedOrderInfo[]?  — почему заказы не создались
└── Error                 — AppFieldError? (jsonb)

Индекс: (MarketplaceAccountId, QueuedAt DESC)
```

`SkippedOrderInfo` — `{ PostingNumber, Reason, OfferIds[] }`, где `Reason` — тот же `ErrorCode`, что и в `AppFieldError` (`marketplaceOrderCardNotMapped`, `marketplaceOrderWarehouseNotMapped` или `marketplaceOrderDraftNotRefreshed` — черновик, который обнаружение этого прогона не встретило, см. [«Планировщик и запуск»](../../marketplaces-orders-specification.md#планировщик-и-запуск)). Список **ограничен первыми 100 записями**; сколько заказов пропущено всего, говорит `OrdersSkipped`. Без потолка прогон по магазину с неразобранным каталогом раздул бы одну строку таблицы на мегабайты, а UI всё равно не показывает больше сотни.

Пропуск заказа обязан быть виден. Молча не создать заказ — худший вариант отказа: на складе о нём узнают в момент, когда отгружать уже поздно. Поэтому причина пропуска сохраняется структурно и показывается в модалке синхронизации сразу по завершении прогона.

**Ошибки хранятся структурно, а не строкой.** `Error` и `LastSyncError` — это `AppFieldError` (`{ Code, Detail, Args }`), тот же тип, что лежит внутри `AppProblemDetails.Errors`. Что это даёт:

- фронт получает машиночитаемый `code` и рисует нужное действие, а не парсит текст;
- `Args` уносит контекст (`marketplaceStatus`, `marketplaceResponse`, `accountId`) без склейки в сообщение;
- тип уже есть в сгенерированном TS-клиенте — он часть `AppProblemDetails`, отдельной работы на фронте не нужно.

Собирать **только** через `AppProblems.MakeError(code, message, args)` — он же проставляет `Detail` в каноническом формате `"camelCaseCode: message"`. Текст `Detail` — англоязычный, для разработчика; локализация делается на фронте по `code` + `args`.

> **Нюанс сериализации.** jsonb пишет сериализатор Npgsql (`EnableDynamicJson()`), а не MVC-шный с `JsonStringEnumConverter`. Значит `ErrorCode` внутри колонки лежит **числом**, а наружу через DTO уезжает camelCase-строкой. Следствие: номера `ErrorCode` **проставлены явно и не перенумеровываются** — новый код берёт следующий свободный номер и объявляется там, где ему место по смыслу; менять номер у существующего значит переинтерпретировать уже записанные ошибки.

### Перечисления

| Перечисление | Значения |
|--------------|----------|
| `MarketplaceType` | `Ozon = 0`, `Wildberries = 1` |
| `MarketplaceWarehouseKind` | `Unknown = 0`, `Fbs = 1`, `Rfbs = 2`, `Express = 3`, `Fbo = 4` |
| `MarketplaceMappingSource` | `Manual = 0`, `AutoOfferId = 1`, `AutoBarcode = 2` |
| `MarketplaceSyncScope` | `Warehouses = 0`, `Cards = 1`, `Orders = 3`, `OrdersBackground = 4`, `OrdersBackfill = 5`, `Accruals = 6`, `All = 2` |
| `MarketplaceSyncStatus` | `Running = 0`, `Success = 1`, `Failed = 2`, `Canceled = 3` |
| `MarketplaceOrderStatus` | `Unknown = 0`, `AwaitingPackaging = 6`, `AwaitingDeliver = 1`, `Delivering = 2`, `Delivered = 3`, `Cancelled = 4`, `Arbitration = 5`, `Split = 7` |
| `MarketplaceReturnKind` | `Unknown = 0`, `Cancellation = 1`, `FullRefusal = 2`, `PartialRefusal = 3`, `CustomerReturn = 4` |
| `MarketplaceReturnScheme` | `Unknown = 0`, `Fbs = 1`, `Fbo = 2` |
| `MarketplaceReturnCompensationStatus` | `Sent = 1`, `Received = 2`, `Canceled = 3`, `DecompensationSent = 4` |
| `MarketplaceAccrualScope` | `Unknown = 0`, `Posting = 1`, `Item = 2`, `Account = 3`, `Container = 4` |
| `MarketplaceAccrualCategory` | `Unknown = 0`, `Sale = 1`, `Commission = 2`, `Logistics = 3`, `ReturnLogistics = 4`, `Processing = 5`, `Acquiring = 6`, `Advertising = 7`, `Storage = 8`, `Penalty = 9`, `Compensation = 10`, `Bonus = 11`, `Services = 12`, `Other = 13`, `DeliveryCharge = 14` |

Номера идут не подряд: значение персистится числом в `MarketplaceSyncRun.Scope` и не перенумеровывается, поэтому новый scope занимает следующее свободное число, а не место по смыслу.

Внутри `All` ездит только то, за чем не нужно следить человеку. `Orders` — рабочий импорт FBS (перевод черновиков в работу), ручной и намеренно вне `All`, потому что при неразобранном каталоге он копит пропуски. `OrdersBackground` — обнаружение черновиков, догон статусов, импорт FBS мимо склада, импорт FBO и импорт возвратов: пропусков не даёт, входит в `All`, а `Orders` выполняет те же шаги, вставляя рабочий импорт после обнаружения и догона FBS. `Accruals` — [начисления](../../marketplaces-accruals-specification.md): входит в `All` последним шагом, отдельно от `OrdersBackground`, чтобы лимитированный финансовый метод не валил догон заказов. `OrdersBackfill` — разовый импорт истории за заданный период, вручную и вне `All`; начисления периода он читает тоже (см. [«Планировщик и запуск»](../../marketplaces-orders-specification.md#планировщик-и-запуск)).

`MarketplaceOrderStatus` — нормализованный набор состояний, схлопывать словарь площадки обязан **провайдер**, как это уже сделано для `MarketplaceWarehouseStatus`. Для Ozon FBS: `awaiting_packaging` → `AwaitingPackaging`; `awaiting_deliver` → `AwaitingDeliver`; `delivering`, `driver_pickup`, `sent_by_seller` → `Delivering`; `delivered` → `Delivered`; `cancelled`, `not_accepted` → `Cancelled`; `cancelled_from_split_pending` → `Split`; `arbitration`, `client_arbitration` → `Arbitration`; всё незнакомое → `Unknown` с `LogWarning`. Словарь FBO — подмножество этого: ни передачи перевозчику, ни арбитража, ни отказа при приёмке, ни разделения у него нет, а `awaiting_packaging` у FBO ложится в `AwaitingDeliver` — собирает площадка, и продавцу различать эти два состояния незачем. Смысл каждого значения и словари Yandex Market и Wildberries — в [marketplaces-fulfillment-specification.md](../../marketplaces-fulfillment-specification.md#нормализация).

Финальные значения — `Delivered`, `Cancelled` и `Split`: отправление в них догон статусов больше не опрашивает. `Unknown = 0` по той же причине, что `MarketplaceWarehouseStatus.Unavailable = 0`: неизвестное состояние не должно выглядеть рабочим.

### Связь с существующим доменом

```
MarketplaceWarehouse.WarehouseId       ──> Warehouse.Id       (Restrict)
MarketplaceCard.CatalogItemId          ──> CatalogItem.Id     (Restrict)
MarketplaceOrder.OrderId               ──> Order.Id           (Cascade, он же PK)
MarketplaceOrder.MarketplaceAccountId  ──> MarketplaceAccount (Restrict)
MarketplaceParcel.MarketplaceOrderId  ──> MarketplaceOrder   (Cascade)
MarketplaceParcel.LabelFileId          ──> DataFile.Id        (Restrict)
MarketplaceParcel.OrderBoxId           ──> OrderBox.Id        (SetNull)
OrderMarketplaceItem.MarketplaceCardId ──> MarketplaceCard.Id (Restrict)
MarketplaceReturn.MarketplaceAccountId ──> MarketplaceAccount (Cascade)
MarketplaceReturn.OrderId              ──> Order.Id           (SetNull)
MarketplaceReturn.OrderMarketplaceItemId ──> OrderMarketplaceItem.Id (SetNull)
MarketplaceReturn.CatalogItemId        ──> CatalogItem.Id     (SetNull)
```

`Restrict` на привязках склада и карточки: удаление склада или позиции каталога, на которую ссылается карточка маркетплейса, должно явно блокироваться, а не тихо обнулять маппинг.

`Restrict` на `MarketplaceOrder.MarketplaceAccountId` меняет поведение удаления аккаунта: раньше `DELETE /accounts/{id}` каскадно сносил склады и карточки, теперь аккаунт с импортированными заказами удалить нельзя — `409 marketplaceAccountHasOrders`. Каскад здесь означал бы удаление заказов вместе с историей сборки и движениями остатков.

`Restrict` на `MarketplaceParcel.LabelFileId` — общее правило подсистемы файлов ([data-files-specification.md](../../data-files-specification.md#правила-ondelete)): ссылка на `DataFile` всегда через настоящий FK и всегда `Restrict`, иначе сборщик мусора посчитает файл осиротевшим.
