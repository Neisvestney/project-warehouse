# Спецификация интеграции с маркетплейсами

## Обзор

Модуль интеграций подключает к WMS внешние торговые площадки. Подключены **Ozon Seller API**, **Wildberries** и **Яндекс Маркет**; площадки различаются провайдером, схема БД у них общая. Яндекс Маркет поддерживает кампании FBS и FBY, карточки, заказы, возвраты и начисления; склады продавца, грузоместа и этикетки относятся к FBS. Продажи FBY импортируются внешними отправлениями FBO. Поставки на склады Маркета, остатки FBY, DBS, запись статусов, маркировок и остатков в Яндекс Маркет не поддерживаются.

Первая версия покрывает четыре задачи:

1. Подключение магазина — хранение учётных данных (`Client-Id` + `Api-Key` у Ozon, токен у Wildberries) в зашифрованном виде.
2. Синхронизация складов маркетплейса и их привязка к `Warehouse` проекта.
3. Синхронизация карточек товаров маркетплейса и их привязка к `CatalogItem`.
4. Наблюдаемость — история запусков синхронизации, статусы, ошибки.

Вторая версия добавляет пятую задачу:

5. **Синхронизация заказов** — импорт отправлений маркетплейса (FBS и FBO) в заказы WMS, отслеживание их статуса на площадке, разовый импорт истории и печать этикеток с артикулами WMS. Отдельный документ: [marketplaces-orders-specification.md](marketplaces-orders-specification.md).

Отправления FBO синхронизируются как внешние продажи; обратная выгрузка остатков в маркетплейс отложена — см. раздел «Отложено».

> **Связь с доменом заказов:** номер отправления живёт в выделенной сущности `MarketplaceOrder` (1:1 с `Order`), а `OrderMarketplaceItem.MarketplaceCardId` — настоящий FK на `MarketplaceCard`. Обоснование — в разделе [«Заказ маркетплейса»](#заказ-маркетплейса-marketplaceorder).

---

## Ozon Seller API — исходные данные

Всё ниже проверено по актуальному `https://docs.ozon.ru/api/seller/swagger.json` (OpenAPI 3.0.0, `info.version` 2.1).

| Параметр | Значение |
|----------|----------|
| Базовый URL | `https://api-seller.ozon.ru` (в спецификации указан как `//api-seller.ozon.ru` — без схемы) |
| Размер спецификации | ~3.4 МБ, 459 путей, все методы — `POST` |
| Аутентификация | Заголовки `Client-Id` и `Api-Key` |
| `securitySchemes` | **Отсутствуют.** Аутентификация описана как обычные обязательные header-параметры `#/components/parameters/Client-Id` и `#/components/parameters/Api-Key` на каждой операции |
| Пагинация | Двух видов: `last_id` (товары) и `cursor` (склады, остатки) |

### Используемые методы

| Метод | `operationId` | Назначение | Ограничения |
|-------|---------------|------------|-------------|
| `POST /v2/warehouse/list` | `WarehouseListV2` | Список складов FBS/rFBS | Пагинация по `cursor` + `limit` |
| `POST /v3/product/list` | `ProductAPI_GetProductList` | Список товаров (идентификаторы) | `limit` 1…1000, пагинация по `last_id` |
| `POST /v3/product/info/list` | `ProductAPI_GetProductInfoList` | Полные данные карточек по идентификаторам | Пакет до 1000 идентификаторов |
| `POST /v1/seller/info` | `SellerAPI_SellerInfo` | Название магазина и реквизиты продавца | Тела запроса нет |
| `POST /v4/posting/fbs/unfulfilled/list` | `PostingFbsUnfulfilledList` | Отправления FBS, не переданные в доставку | Пагинация по `cursor` + `limit` 1…100 |
| `POST /v4/posting/fbs/list` | `PostingFbsList` | Отправления FBS по фильтру | `filter.since`/`filter.to` обязательны, период до года; `filter.order_numbers` до 100; пагинация по `cursor` + `limit` 1…100 |
| `POST /v3/posting/fbs/get` | `PostingAPI_GetFbsPostingV3` | Одно отправление по `posting_number` | Одно отправление за запрос |
| `POST /v3/posting/fbs/package-label/create` | `PostingFbsPackageLabelCreate` | Задание на формирование этикеток | Только статус `awaiting_deliver`; повторный вызов по тем же номерам возвращает то же задание |
| `POST /v2/posting/fbs/package-label/get` | `PostingFbsPackageLabelGet` | Статус задания и ссылка на файл с этикетками | Одно задание за запрос |
| `POST /v1/returns/list` | `returnsList` | Возвраты FBS и FBO | Не больше одного фильтра по дате; пагинация по `last_id` + `limit` 1…500 |
| `POST /v1/finance/accrual/by-day` | `GetFinanceAccrualByDay` | [Начисления](marketplaces-accruals-specification.md) за один день | Beta; пагинация по `last_id`, курсор живёт 15 минут; `429` около одного запроса в секунду |
| `POST /v1/finance/products/buyout` | `GetFinanceProductsBuyout` | [Выкупленные Ozon товары](marketplaces-accruals-specification.md#выкупленные-площадкой-товары) за период | Период не длиннее 31 дня, без пагинации; нет даты и валюты строки; квота куда строже журнальной, `429` не ретраится |

> **Ограничение:** `POST /v1/warehouse/list` помечен в спецификации как устаревающий с датой отключения 7 апреля 2026 года. Использовать только `/v2/warehouse/list`.

Поля ответа `/v2/warehouse/list` (элемент `warehouses[]`), релевантные WMS:

```
warehouse_id       — int64, внешний идентификатор склада
name               — string, название склада в кабинете продавца
status             — string, статус склада
warehouse_type     — string
is_rfbs            — bool
is_express         — bool
is_kgt             — bool
created_at         — date-time
updated_at         — date-time
address_info       — { address, latitude, longitude, utc }
```

Поля ответа `/v3/product/info/list` (элемент `items[]`), релевантные WMS:

```
id                 — int64, product_id (первичный внешний идентификатор карточки)
sku                — int64, SKU Ozon
offer_id           — string, артикул продавца — ключ автосопоставления
name               — string
barcodes           — string[], второй ключ автосопоставления
primary_image      — string[]
images             — string[]
price / old_price  — string (десятичное число строкой)
currency_code      — string
is_archived        — bool
is_autoarchived    — bool
created_at         — string
updated_at         — string
```

Поля ответа `/v1/seller/info` (объект `company`), релевантные WMS:

```
name               — string, название магазина на Ozon → MarketplaceAccount.Name
legal_name         — string, полное наименование юрлица
inn                — string
ogrn               — string
ownership_form     — string, форма собственности
country / currency / tax_system — не сохраняются
```

Соседние объекты ответа — `ratings` и `subscription` — намеренно игнорируются: это метрики продавца, а не реквизиты, и меняются они постоянно.

`POST /v3/product/list` возвращает только `offer_id`, `product_id`, `sku`, `archived`, `has_fbo_stocks`, `has_fbs_stocks` — этого недостаточно для карточки, поэтому список всегда догружается методом `/v3/product/info/list`.

Поля ответа `/v4/posting/fbs/unfulfilled/list` (элемент `postings[]`), релевантные WMS:

```
posting_number      — string, номер отправления — первичный внешний идентификатор
order_number        — string, номер заказа, к которому относится отправление
status              — string, статус отправления
substatus           — string, подстатус
in_process_at       — date-time, начало обработки отправления
shipment_date       — date-time, до какого времени нужно собрать → PlannedShipmentAt
tracking_number     — string
multi_box_qty       — int, количество коробок
is_multibox         — bool
delivery_method     — { id, name, warehouse_id, warehouse, tpl_provider }
products[]          — { sku, offer_id, name, quantity, price, product_color }
```

`/v3/posting/fbs/get` отдаёт то же самое в `result` (тип `v3FbsPostingDetail`) плюс `cancellation` — причину отмены.

Ответ `/v4/posting/fbs/list` **не является надмножеством** ответа `/v3/posting/fbs/get`. Только в карточке отдельного отправления есть `additional_data`, `courier`, `delivery_price`, `fact_delivery_date`, `previous_substatus`, `provider_status`, `product_exemplars`, `related_postings`, `related_weight_postings`; только в списке — `delivery_schema`, `destination_place_id`, `destination_place_name`, `is_click_and_collect`, `is_presortable`, `quantum_id`, `volume_weight`. Статус, подстатус и трек-номер есть в обоих, поэтому [догон статусов](marketplaces-orders-specification.md#догон-статусов) обходится списком.

### Формирование этикеток

Этикетка выдаётся двумя вызовами. `/v3/posting/fbs/package-label/create` принимает `posting_numbers` и отвечает списком `tasks[]`, каждый элемент — `task_id` и `task_type` (`big_label` или `small_label`). `/v2/posting/fbs/package-label/get` принимает один `task_id` и отвечает `status.code` (`pending`, `in_progress`, `completed`, `error`), счётчиками `postings_count` / `printed_postings_count`, списком `unprinted_postings[]` с причиной по каждому непропечатанному отправлению и — по готовности — ссылкой `file_url`.

`create` **идемпотентен**: повторный вызов с тем же набором номеров возвращает тот же `task_id`, поэтому неоконченное задание нигде не хранится — следующий запрос подберёт его сам.

`file_url` ведёт на публичный CDN (`ir.ozone.ru`) и скачивается **без** `Client-Id`/`Api-Key`; отдельный HTTP-клиент `ozon-label-download` намеренно не несёт учётных данных. Путь временный, поэтому файл забирается сразу. `Content-Type` приходит `application/octet-stream` и не используется — тип проставляется своим, а сигнатура `%PDF` проверяется по байтам.

> **Найдено при реализации: задание отвечает `NO_POSTINGS_FOR_BATCH_DOWNLOAD`.** Так `create` отклоняет отправление, для которого этикетка не печатается. Это штатная неготовность, а не отказ интеграции, поэтому маркер лежит в общем хелпере распознавания вместе с текстовыми — см. [«Неготовность этикетки»](#неготовность-этикетки--не-ошибка).

> **Найдено при реализации: на этикетке напечатан `scanit` или номер отправления** — смотря по формату, см. [«Получение этикеток»](marketplaces-orders-specification.md#получение-этикеток). Шрифт в PDF — сабсет с CID-кодировкой, поэтому штрихкод не виден ни в сыром файле, ни в распакованном контент-стриме: коды глифов приходится отображать обратно через `ToUnicode`-таблицу шрифта. Реализация — `Infrastructure/Labels/LabelTextReader.cs`; на этом стоит [сопоставление страниц отправлениям](marketplaces-orders-specification.md#получение-этикеток).
>
> **Границы склейки решают всё.** Ozon дробит один штрихкод на **разные текстовые объекты** `BT`/`ET` — `ii5008208` в одном, `7036` в другом, — поэтому внутри контент-стрима строки склеиваются в порядке потока, иначе штрихкод распался бы. Разрыв строки ставится только при **смене шрифта** (`Tf` с другим шрифтом или кеглем): куски одного штрихкода набраны одним шрифтом, а соседний текст — нет. На этикетке с номером отправления прямо перед номером стоит название склада, которое кончается цифрой (`ШЕРЕГЕШ_1` мелким кеглем, затем `0127849730-0809-1` крупным), и без разрыва номер отвергался бы проверкой краёв ниже. А вот сами контент-стримы разделяются: один стрим — один автор, этикетка площадки отдельно от всего, что нанесено поверх. Без этого разделения наши же артикулы прилипали бы к штрихкоду (`ii50082106071` + `WD-x24`) и ломали сопоставление. Сверх того совпадение отвергается, если к нему с любого края примыкает **цифра** — так более длинный код не выдаёт себя за более короткий. Примыкающая буква допустима: иначе совпадение терялось бы на любой этикетке, где напечатано хоть что-то ещё.

> **Найдено при реализации: словарь статусов в фильтре уже, чем в ответе.** Спецификация перечисляет у `posting.v4.PostingFbsListRequest.Filter.statuses` тринадцать значений, но живой `/v4/posting/fbs/list` отвергает `sent_by_seller` с `400` и перечисляет в тексте ошибки двенадцать, которые действительно принимает. Поэтому набор, которым **спрашивают**, задаётся отдельно от набора, который **разбирают** в ответе (`RawStatusesOf` против `ToOrderStatus` в `OzonClient`): значение, которое площадка может вернуть, не обязано быть значением, по которому она даст фильтровать. Добавляя статус в фильтр, сверяйся с ответом площадки, а не со спецификацией.

> **Найдено при реализации: в `products[]` отправления нет `product_id`.** Ни `posting.v4...Postings.Products`, ни `v3PostingProductDetail` его не содержат — только `sku` и `offer_id`. А `MarketplaceCard.ExternalId` — это именно `product_id`. Поэтому позиция отправления сопоставляется с карточкой **по `Sku`, затем по `OfferId`**; ради этого заведён индекс `(MarketplaceAccountId, Sku)`.

### Как Ozon представляет цвета и размеры

Отдельной сущности «вариант товара» в API **нет**. Каждый цвет и каждый размер — это самостоятельный товар со своим `product_id`, `offer_id` и `sku`; объединение их в одну карточку на витрине чисто визуальное:

- `/v3/product/info/list` отдаёт `model_info: { model_id, count }` — `model_id` общий у всех товаров, объединённых на одной карточке, `count` — сколько их;
- значения цвета и размера лежат в характеристиках товара (`/v4/product/info/attributes` → `attributes[] { id, values[] }`), а какой `attribute_id` означает «Цвет», а какой «Размер», зависит от типа товара и выясняется через `/v1/description-category/attribute`;
- в отправлении FBS цвет приезжает готовой строкой в `products[].product_color`.

**Следствие для WMS: модель менять не нужно.** Раз каждый цвет/размер — отдельный товар со своим `offer_id`, он естественно ложится на одну `MarketplaceCard`, а та привязывается к своему `CatalogItem`. `ModelId` и характеристики **не сохраняются**: группировка карточек по модели в UI и разбор атрибутов дали бы ещё один постраничный обход всего каталога Ozon плюс справочник категорий, а рабочего сценария за этим нет.

### Методы для будущих этапов

Не генерируются, но зарезервированы в whitelist-е спецификации:

| Метод | Назначение |
|-------|------------|
| `POST /v2/products/stocks` | Обновление остатков в Ozon |
| `POST /v2/product/info/stocks-by-warehouse/fbs` | Остатки FBS по складам |

`POST /v4/posting/fbs/list` в whitelist входит, но **рабочий импорт FBS идёт не через него**: его фильтр требует `since` и `to`, то есть заставляет держать окно по датам и рисковать пропущенными заказами на его границе. Обнаружение работает через `/v4/posting/fbs/unfulfilled/list`, где обязательного окна нет (см. [«Обнаружение отправлений FBS»](marketplaces-orders-specification.md#обнаружение-отправлений-fbs)), а `/v4/posting/fbs/list` обслуживает [догон статусов](marketplaces-orders-specification.md#догон-статусов) и импорт истории: там период задан явно, и граница окна ничего не решает.

`POST /v3/posting/fbo/list` — единственный источник отправлений FBO: и обнаружение, и догон статусов идут через него, во втором случае по `filter.posting_numbers`. Оба фильтра требуют `since`/`to` и ограничены годом, поэтому запрос за более длинный период режется на окна шириной `OzonOptions.PostingPeriodWindowDays`.

`POST /v1/returns/list` — источник [возвратов](marketplaces-returns-specification.md). Годового предела у его периодов нет: импорт истории за несколько лет уходит одним запросом с курсором.

---

## Генерация C#-клиента

### Проблема

Прямая генерация по полной спецификации Ozon неприемлема: 459 путей и несколько тысяч схем дают десятки тысяч строк сгенерированного кода, долгую сборку и нечитаемые диффы при каждом обновлении спецификации. Кроме того, `Client-Id` и `Api-Key` объявлены как обязательные header-параметры каждой операции — NSwag вынесет их в сигнатуру **каждого** метода, что делает клиент неудобным и провоцирует протечку ключей по коду.

### Конвейер

```
src/Marketplaces/Generator/
  └── Neisvestney.Marketplaces.Generator/ — общее ядро генераторов (не пакуется)
      ├── SpecLoader.cs                — чтение JSON/YAML-спеки в JsonNode
      ├── SpecTrimmer.cs               — whitelist, вырезание параметров, замыкание $ref, слияние источников
      ├── SpecSanitizer.cs             — санитайзинг, вырезание описаний, именование inline-схем, сплющивание имён
      └── ClientGenerator.cs           — общие настройки NSwag и запись .g.cs

src/Marketplaces/Shared/               — исходники, общие для библиотек клиентов (терпимые конвертеры)

src/Marketplaces/specs/                — сырые спецификации всех площадок (не коммитится)
  ├── ozon/swagger.json
  ├── wildberries/<раздел>.yaml
  ├── avito/<раздел>.json
  └── yandex-market/                   — распакованный репозиторий спеки (openapi/, LICENSE)

src/Marketplaces/Wildberries/          — устройство в разделе «Клиент Wildberries»
src/Marketplaces/YandexMarket/         — устройство в разделе «Клиент Yandex Market»
src/Marketplaces/Avito/                — устройство в разделе «Клиент Avito»

src/Marketplaces/Ozon/
  ├── generator/
  │   ├── paths.whitelist.json         — список используемых путей + зарезервированные
  │   ├── generate-client.cs           — выгрузка, обрезка, санитайзинг, генерация
  │   └── ozon-openapi.trimmed.json    — результат обрезки (не коммитится)
  └── Neisvestney.Marketplaces.Ozon/   — библиотека клиента, без ссылок на сервер
      ├── Generated/OzonApiClient.g.cs — вывод NSwag (коммитится)
      ├── OzonApiClientSerialization.cs — partial-хуки сгенерированного клиента
      ├── OzonAuthHandler.cs           — DelegatingHandler, подстановка заголовков
      └── OzonCredentials.cs           — OzonCredentials + IOzonCredentialsProvider

src/ProjectWarehouse.Server/Integrations/
  ├── Abstractions/                — провайдер-нейтральные контракты и модели
  ├── Ozon/
  │   ├── OzonClient.cs                  — обёртка: пагинация, ошибки, маппинг
  │   ├── OzonRequestCredentials.cs      — IOzonCredentialsProvider поверх MarketplaceRequestContext
  │   ├── MarketplaceRequestContext.cs   — ambient-учётка для хендлера
  │   └── OzonMarketplaceProvider.cs     — реализация IMarketplaceProvider
  └── Sync/
      ├── MarketplaceSyncQueue.cs        — bounded Channel заявок
      ├── MarketplaceSyncWorker.cs       — BackgroundService + реконсиляция при старте
      ├── PostgresAdvisoryLock.cs        — лок на выделенном соединении
      └── MarketplaceSyncScanJob.cs      — Quartz-джоб

Services/MarketplaceSyncService.cs      — склады, карточки, автосопоставление
```

**Клиент — отдельная библиотека под будущий NuGet-пакет.** `src/Marketplaces/Ozon/` самодостаточна: генератор, спека и проект `Neisvestney.Marketplaces.Ozon` не ссылаются ни на что в `src/ProjectWarehouse.Server`, и папку можно вынести в отдельный репозиторий как есть. Граница проходит так:

- **в библиотеке** — то, что нужно любому потребителю Ozon Seller API: сгенерированный клиент, его partial-хуки сериализации, `OzonAuthHandler` и контракт учётки `IOzonCredentialsProvider`. Namespace — `Neisvestney.Marketplaces.Ozon`, совпадает с именем проекта;
- **в сервере** — всё, что знает про домен WMS: `OzonClient` с маппингом в `External*`, провайдер, ambient-контекст аккаунта, логирование ответов, категории начислений.

`generator/` — соседняя с проектом папка: SDK-проект компилирует все `*.cs` внутри своей папки, поэтому file-based-скрипт с top-level statements и директивами `#:project` должен лежать вне её. Папки `generator/`, `src/Marketplaces/Generator` и `src/Marketplaces/specs` исключены из Docker-контекста (`.dockerignore`), а `Dockerfile` копирует csproj библиотеки перед `dotnet restore` вместе с серверным.

Конвейер каждой площадки — **file-based-скрипт C#** (`dotnet run generate-client.cs`), возможность .NET 10 запускать одиночный `.cs`-файл без своего `.csproj`. Общая часть — чтение спеки, обрезка, санитайзинг, вызов NSwag — живёт в проекте `Neisvestney.Marketplaces.Generator`, и скрипт подключает его директивой:

```csharp
#!/usr/bin/env dotnet
#:project ../../Generator/Neisvestney.Marketplaces.Generator/Neisvestney.Marketplaces.Generator.csproj

using Neisvestney.Marketplaces.Generator;
// ...
```

В скрипте остаётся только то, что специфично для площадки: откуда выгружать спеку, какие параметры вырезать, что чинить сверх общего санитайзинга, как назвать клиент. Новая площадка собирает свой конвейер из `SpecLoader`, `SpecTrimmer`, `SpecSanitizer` и `ClientGenerator`; правка, нужная всем площадкам, идёт в ядро. Каталог скрипта скрипт берёт через `[CallerFilePath]`, поэтому запускается из любой рабочей папки.

Ядро подключает библиотеку `NSwag.CodeGeneration.CSharp`, а не консольный `NSwag.ConsoleCore`: последний — это CLI-пакет, вызвать его можно только запуском отдельного процесса. Генерация выполняется в процессе через `OpenApiDocument.FromFileAsync` + `CSharpClientGenerator`, поэтому `.nswag`-файлов нет — настройки собраны в `ClientGenerator.DefaultSettings`, а скрипт площадки дописывает свои.

Почему не PowerShell:

- Обрезка спецификации — это обход графа `$ref` с транзитивным замыканием. `System.Text.Json.Nodes` даёт для этого нормальную мутабельную модель документа; в PowerShell то же самое пишется через `ConvertFrom-Json -AsHashtable` и рекурсию по хеш-таблицам, что заметно многословнее и хуже читается.
- Скрипт живёт в одном языке с остальным репозиторием — правит его тот же человек, что и сервер.
- Дополнительный инструментарий не нужен: .NET 10 SDK и так обязателен, проект собирается под `net10.0`.
- NSwag подключается `PackageReference` ядра, а не заранее установленным глобальным инструментом, — версия генератора зафиксирована в репозитории.

**Шаг 1 — выгрузка** (`--fetch`). `docs.ozon.ru` отдаёт `swagger.json` только браузероподобным клиентам: `curl` без корректных заголовков получает петлю редиректов (`?__rr=N`) либо `403`. Скрипт задаёт `User-Agent`, `Accept` и `Referer` на `HttpClient`; при неудаче спецификация выгружается вручную из браузера в `src/Marketplaces/specs/ozon/swagger.json`. Именно поэтому **сгенерированный клиент коммитится в репозиторий** — сборка не должна зависеть ни от доступности `docs.ozon.ru`, ни от того, пропустит ли он запрос.

> **Проверено на практике:** заголовков недостаточно — защита завязана не только на них. `HttpClient` получает `403`, `curl` с полным набором браузерных заголовков — петлю редиректов до исчерпания лимита. Рабочий путь один: открыть URL в браузере и сохранить ответ. `--fetch` оставлен на случай, если Ozon ослабит защиту; при неудаче скрипт печатает инструкцию и выходит с кодом 1, не затирая существующий raw-файл.

**Шаг 2 — обрезка:**

1. Оставить только пути из `paths.whitelist.json`.
2. Удалить из каждой операции параметры `Client-Id` и `Api-Key` (`$ref` на `#/components/parameters/*`).
3. Транзитивно собрать из оставшихся операций все достижимые `components.schemas`, остальное выбросить.
4. Прописать `servers[0].url = "https://api-seller.ozon.ru"` — исходное значение `//api-seller.ozon.ru` без схемы NSwag разбирает некорректно.
5. **Санитайзинг.** Спека объявляет себя как OpenAPI 3.0.0, но содержит наследие Swagger 2.0, которое NJsonSchema не переваривает:
   - `required: true` булевым внутри схемы свойства (в 3.0 это массив имён на объекте-владельце) — падение при разборе;
   - схемы массивов с `items`, но **без** `"type": "array"` — молча генерируются как `object?` вместо типизированной коллекции (задевает `productv3GetProductListResponseResult.items` и фильтры запроса);

   Санитайзер обходит документ **по позициям схем** (`schema`, `schemas`, затем `properties`/`items`/`allOf`/…), а не рекурсией по всем узлам: слепой обход принял бы `properties`-словарь за схему всякий раз, когда у объекта есть свойство с именем `items` или `type` — в спеке Ozon есть и то, и другое.

Результат — файл на ~96 КБ вместо 3.4 МБ (459 путей → 3).

Запуск:

```
dotnet run src/Marketplaces/Ozon/generator/generate-client.cs -- --fetch   # выгрузить, обрезать, сгенерировать
dotnet run src/Marketplaces/Ozon/generator/generate-client.cs              # обрезать и сгенерировать из specs/ozon/
```

Разделитель `--` обязателен: без него `dotnet` разберёт `--fetch` как собственный аргумент.

**Шаг 3 — генерация** (`ClientGenerator.DefaultSettings`, общие для всех площадок, кроме имён):

| Настройка | Значение | Причина |
|-----------|----------|---------|
| `namespace` | `Neisvestney.Marketplaces.Ozon` | Совпадает с именем проекта библиотеки |
| `className` | `OzonApiClient` | |
| `operationGenerationMode` | `SingleClientFromOperationId` | После обрезки методов немного — дробить на клиенты по тегам незачем |
| `injectHttpClient` | `true` | Конструктор принимает `HttpClient` → работает с `IHttpClientFactory` |
| `useBaseUrl` | `false` | `BaseAddress` задаётся при регистрации `HttpClient` |
| `generateClientInterfaces` | `true` | `IOzonApiClient` подменяется в тестах |
| `jsonLibrary` | `SystemTextJson` | В проекте нет Newtonsoft |
| `generateNullableReferenceTypes` | `true` | `<Nullable>enable</Nullable>` в csproj |
| `generateOptionalParameters` | `false` | Явные параметры читаются однозначно |
| `arrayType` / `arrayInstanceType` | `IReadOnlyList` / `List` | |
| `responseArrayType` / `parameterArrayType` | `IReadOnlyList` / `IEnumerable` | Ответ-массив не превращается в `ICollection` |
| `numberType` / `numberFloatType` / `numberDoubleType` | `decimal` | Деньги приходят как `number` с любым форматом или без него; двоичная плавающая точка теряет копейки. STJ читает JSON-число в `decimal` без потерь, а число вне диапазона `decimal` (~7.9·10²⁸) роняет весь ответ — мусор от API должен падать, а не превращаться в значение |
| `dateTimeType` | `System.DateTimeOffset` | Ozon отдаёт смещения; в домене они конвертируются в UTC |
| `exceptionClass` | `OzonApiException` | Единая точка перехвата |
| `classStyle` | `Poco` | Никакого `INotifyPropertyChanged` |

`generateUpdateJsonSerializerSettingsMethod` оставлен включённым: с `false` NSwag убирает объявление partial-метода, но оставляет его вызов в конструкторе — сгенерированный файл не компилируется. Заодно это единственная точка, куда можно дошить недостающее поведение — рукописный `Neisvestney.Marketplaces.Ozon/OzonApiClientSerialization.cs` реализует два partial-хука:

- `UpdateJsonSerializerSettings` — регистрирует `TolerantEnumConverter` и `TolerantStringConverter`. NSwag для enum'а **внутри коллекции** конвертер не вешает (оставляет в коде `TODO(system.text.json): Add ItemConverterType...`), поэтому без конвертера на options `working_days: ["MONDAY"]` падал бы с «The JSON value could not be converted».
- `Initialize` — включает `ReadResponseAsString`. По умолчанию NSwag читает тело потоком и кладёт в `OzonApiException.Response` **пустую строку**; в результате отказ Ozon доезжал до `MarketplaceSyncRun.Error` голым кодом статуса, без причины. Буферизовать только ошибки нельзя: `ReadObjectResponseAsync` объявлен в сгенерированной половине класса, переопределить его из своей partial-половины невозможно.

**Enum-свойства.** На каждое enum-свойство NSwag вешает `[JsonConverter(typeof(JsonStringEnumConverter<T>))]`. Этот атрибут важнее конвертеров из options и не читает `[EnumMember]`, так что значение вроде `"Склад WB"` падает, хотя оно есть в спеке. Генератор заменяет атрибут на `TolerantEnumConverter<T>` (параметр `enumConverter` у `ClientGenerator.GenerateAsync`). Конвертер сопоставляет значение по `[EnumMember]`, затем по имени члена. Неизвестное значение он сводит к значению по умолчанию, а не роняет страницу: площадки расширяют enum'ы без предупреждения, а сгенерированный клиент — снимок спеки. Целочисленные enum'ы (`cargoType: 1`, члены `_1`) пишутся числом.

**Общие исходники.** Терпимые конвертеры лежат в `src/Marketplaces/Shared/` и подключаются в каждую библиотеку ссылкой (`<Compile Include="..\..\Shared\*.cs" LinkBase="Shared" />`), компилируясь в неё как `internal`. Так у пакетов площадок нет общей зависимости, а код — в одном месте. В `Shared` попадает только транспортный и сериализационный код, идентично нужный минимум двум библиотекам; маппинг в домен WMS остаётся на сервере.

Генерация запускается **вручную** через `generate-client.cs`, вывод коммитится. Это зеркалит подход фронтенда (`npm run generate-api` + закоммиченный `src/api`) и сохраняет детерминированность и офлайн-собираемость. Сгенерированный файл исключается из анализаторов через `.editorconfig` в папке `Generated/`.

**Сырые спецификации.** Все выгруженные спеки лежат в одной папке `src/Marketplaces/specs/<площадка>/`, и она целиком в `.gitignore`. Скрипты читают raw только оттуда, `--fetch` пишет туда же. Спеки Ozon и Avito скриптом не выгрузить (антибот), поэтому эту папку переносят между машинами как есть. Wildberries и Yandex Market восстанавливаются через `--fetch` на любой машине. Обрезанная спека пересобирается из raw и лежит рядом со своим скриптом. Описания операций и полей Ozon, Wildberries и Avito читают здесь же, в raw: в сгенерированном клиенте их нет.

**Без текста документации.** Условия Ozon, Wildberries и Avito запрещают копировать их документацию. Поэтому их обрезанные спецификации тоже в `.gitignore`, как и `tools/marketplaces/`. Скрипт площадки вызывает `SpecSanitizer.StripDocumentation`, и тот до генерации вырезает строковые `description` и `summary`. Иначе NSwag перенёс бы их в XML-доки и тексты исключений. В клиент попадают только имена операций, типов, полей и значения enum'ов. Шаг вызывается из скрипта, а не из ядра: площадка, чью спецификацию можно распространять, его пропускает.

**Шаг 4 — обёртка.** Сгенерированный клиент наружу модуля не выходит. `OzonClient : IOzonClient` предоставляет доменно-осмысленные операции и берёт на себя то, чего в сгенерированном коде нет:

```
IOzonClient
  Task<IReadOnlyList<OzonWarehouse>> GetWarehousesAsync(ct)
      — цикл по cursor до исчерпания, limit 200
  IAsyncEnumerable<IReadOnlyList<OzonProductCard>> GetCardsAsync(ct)
      — цикл по last_id + догрузка /v3/product/info/list теми же пакетами
  Task PingAsync(ct)
      — /v2/warehouse/list с limit=1, проверка учётных данных
```

Размеры страниц ограничены сверху самой спекой, а сгенерированный клиент их не валидирует: `/v2/warehouse/list` отвергает `limit > 200` (`maximum: 200` в схеме запроса), `/v3/product/list` допускает до 1000. Превышение возвращается как `400` от Ozon, а не как ошибка компиляции.

**Две ловушки, всплывшие при расширении whitelist'а на пути заказов, обе решены в `SpecSanitizer`.**

- NJsonSchema типизирует схему по **последнему сегменту** имени после точки, поэтому `posting.v4.…SortDir.Enum`
  и `posting.v3.FbsPosting.Container.CargoType.Enum` обе становились `Enum`, а NSwag разводил их суффиксами
  `Enum2` / `Enum3` — по порядку объявления, то есть имена типов поехали бы от любого обновления спеки. Вдобавок
  сгенерированный `enum Enum` перекрывал `System.Enum` внутри своего неймспейса и ронял сборку. Поэтому точечные
  имена схем **сплющиваются** в плоский PascalCase (`PostingFbsUnfulfilledListRequestSortDirEnum`), а ссылки
  переписываются.
- `v3PostingProductDetail.jw_uin` объявлен как `"type": "array of strings"` — такого типа в JSON Schema нет.
  Санитайзер вычищает любой недопустимый `type`, печатая каждую правку в консоль.

> **Nullable enum'ы уезжали в схему числом.** Трансформер enum-схем в `Program.cs` проверял `type.IsEnum`, а у
> nullable-свойства `context.JsonTypeInfo.Type` — это `Nullable<TEnum>`, для которого `IsEnum` равен `false`.
> В результате `MarketplaceSyncStatus` и `MarketplaceMappingSource` уезжали в OpenAPI как `integer`, а
> сгенерированный клиент объявлял их `= number`, хотя рантайм отдавал camelCase-строки. Исправлено разворотом
> `Nullable.GetUnderlyingType` перед проверкой; правка общая и чинит любой будущий nullable enum.

### Клиент Wildberries

```
src/Marketplaces/Wildberries/
  ├── generator/
  │   ├── paths.whitelist.json               — операции по разделам + зарезервированные
  │   ├── generate-client.cs                 — выгрузка, обрезка, слияние, генерация
  │   └── wildberries-openapi.trimmed.json   — результат обрезки (не коммитится)
  └── Neisvestney.Marketplaces.Wildberries/
      ├── Generated/WildberriesClients.g.cs      — вывод NSwag: по клиенту на хост
      ├── Generated/WildberriesHosts.g.cs        — базовые адреса клиентов, prod и sandbox
      ├── Generated/WildberriesClientHooks.g.cs  — partial-хуки каждого клиента → WildberriesClientSetup
      ├── WildberriesSerialization.cs            — WildberriesClientSetup: конвертеры и ReadResponseAsString
      ├── WildberriesAuthHandler.cs              — DelegatingHandler, заголовок Authorization
      └── WildberriesCredentials.cs              — WildberriesCredentials + IWildberriesCredentialsProvider
```

Граница библиотеки та же, что у Ozon: ни одной ссылки на сервер, namespace `Neisvestney.Marketplaces.Wildberries`.

**Источник.** Спека WB разбита на разделы — отдельные YAML-файлы OpenAPI 3.0 по адресу `https://dev.wildberries.ru/api/swagger/yaml/ru/<раздел>.yaml` (`01-general`, `02-items`, `03-orders-fbs`, …). Эти URL отдаются без антибота, поэтому `--fetch` работает штатно и выгружает в `specs/wildberries/` только разделы, упомянутые в whitelist'е.

```
dotnet run src/Marketplaces/Wildberries/generator/generate-client.cs -- --fetch   # выгрузить, обрезать, сгенерировать
dotnet run src/Marketplaces/Wildberries/generator/generate-client.cs              # обрезать и сгенерировать из specs/wildberries/
```

**Whitelist по операциям.** `sources` группирует записи по разделу, запись — `"МЕТОД /путь"`. Голый путь (как у Ozon) взял бы все операции под ним, а у WB чтение и запись делят путь: `POST /api/v3/stocks/{warehouseId}` читает остатки, `PUT` того же пути их перезаписывает. Операции WB помечены `x-readonly-method`: на `false` генератор падает, так что запись в клиенте появляется только осознанной правкой скрипта; операция без флага проходит с предупреждением в консоли — её надо проверить глазами. `reserved` — операции следующих этапов, не генерируются.

**Клиент на хост.** У WB около двадцати хостов (`marketplace-api`, `content-api`, `statistics-api`, …), и каждый путь объявляет свои `servers`. Генератор берёт production-хост пути, помечает его операции тегом группы (`marketplace-api.wildberries.ru` → `Marketplace`) и генерирует `Wildberries{Group}Client` через `MultipleClientsFromFirstTagAndOperationId`. DTO общие для всех клиентов, а `BaseAddress` каждого клиента берётся из `WildberriesHosts` (`Marketplace`, `MarketplaceSandbox`, …). Один `HttpClient` на все хосты не используется: песочница переключается по хостам, лимиты запросов WB тоже считаются по категориям API.

**Слияние разделов.** Каждый раздел обрезается отдельно, затем `SpecTrimmer.Merge` сводит их в один документ. Компоненты с одинаковым именем и одинаковым телом схлопываются. При разных телах компонент переименовывается в `{Раздел}{Имя}` во всех разделах, где встречается (`responses/401` → `OrdersFbs401`), а ссылки переписываются. Каждое переименование печатается в консоль.

**Имена inline-схем.** Тела запросов и ответов WB описаны inline, и NSwag назвал бы их по порядку: `Response2…Response23`, `Body2`. Такие номера сдвигаются от любой правки whitelist'а. `SpecSanitizer.NameInlineSchemas` выносит их в компоненты с именами от `operationId`: `GetV3OrdersResponse`, `PostV3OrdersStickersRequest`, enum-параметры — `PostV3OrdersStickersType`, элемент массива — `…Item`. Схемы с одинаковым телом делят один компонент.

**Хуки.** NSwag объявляет `UpdateJsonSerializerSettings` и `Initialize` отдельно в каждом классе клиента, поэтому генератор пишет `WildberriesClientHooks.g.cs`, где хуки всех клиентов передают управление в `WildberriesClientSetup`. Там терпимые конвертеры и `ReadResponseAsString` — по тем же причинам, что у Ozon.

**Строковые enum'ы тел.** WB присылает значения, которых нет в enum'ах спеки (`wbStatus` `canceled_by_carrier`, `cancel_carrier`), а терпимый конвертер свёл бы их к первому члену. Поэтому `StripBodyStringEnums` до именования схем снимает `enum` со строковых схем в телах запросов и ответов: такие поля генерируются простыми строками. Enum'ы query-параметров (`PostV3OrdersStickersType`, размеры стикера) остаются.

**Даты тел.** Отчёт о реализации присылает `""` в датах, у которых нет значения (`fixTariffDateFrom`), а NSwag вешает свой `DateFormatConverter` атрибутом на каждое свойство `format: date`, и конвертеры опций до него не достают. `StripBodyDateFormats` снимает `format: date` со строковых схем в телах: такие поля генерируются строками, а провайдер читает из них календарный день сам (`ParseDay`). Строка отчёта без `rrDate` датируется концом периода отчёта (`dateTo`). Query-параметры формат сохраняют.

**Целые — `int64`.** Id сборочных заданий, стикеров, `shk` и строк отчёта переваливают за `int.MaxValue`, а спека объявляет многие из них `int32`. `WidenIntegers` последним шагом переводит каждую целочисленную схему без `enum` в `int64`.

**Сериализация запроса.** `WildberriesClientSetup` ставит `DefaultIgnoreCondition = WhenWritingNull`: незаданное необязательное поле тела не уходит в запрос `null`'ом, которого спека не допускает. Целочисленный enum `TolerantEnumConverter` пишет именем члена, а не числом, поэтому запрос карточек уходит без `filter` (`withPhoto`).

**Аутентификация.** Токен идёт в заголовок `Authorization` как есть, без схемы `Bearer`. Параметр вырезается из спеки, а подставляет его `WildberriesAuthHandler`, который берёт учётку у `IWildberriesCredentialsProvider`; серверная реализация — `WildberriesRequestCredentials` поверх того же `MarketplaceRequestContext`. Это тот же контракт, что у Ozon: один `HttpClient` обслуживает много аккаунтов.

**Регистрация.** `Program.cs` регистрирует шесть клиентов (`Common`, `Content`, `Marketplace`, `SellerAnalytics`, `Finance`, `Statistics`) через `AddWildberriesClient` с тем же resilience-хендлером, что у Ozon: таймауты от `Marketplaces:Wildberries:TimeoutSeconds`, отдельный ретрай `429` по `RateLimitRetryAttempts` / `RateLimitRetryDelayMs`. Исключение — `WildberriesFinanceClient`: отчёт о реализации разрешает один вызов в минуту, поэтому хендлер его не ретраит вовсе, а таймаут попытки у него — `ReportTimeoutSeconds`; страницы отчёта повторяет сама обёртка, см. [«Wildberries»](marketplaces-accruals-specification.md#wildberries). `WildberriesStatisticsClient` тоже получает таймаут `ReportTimeoutSeconds` — его страница доходит до десятков мегабайт, — но `429` ретраит как остальные: лимит метода — вызов в минуту со всплеском до десяти. Все шесть клиентов просят ответ сжатым (`AutomaticDecompression`). Обёртка `WildberriesClient : IWildberriesClient` (`Integrations/Wildberries/`) — доменные операции поверх сгенерированных клиентов; `WildberriesMarketplaceProvider` заворачивает `WildberriesApiException` в `MarketplaceApiException`, а полное тело ответа пишет `WildberriesResponseLogging.LogFailedResponse`.

### Клиент Yandex Market

```
src/Marketplaces/YandexMarket/
  ├── generator/
  │   ├── paths.whitelist.json                — операции + бинарные ответы + зарезервированные
  │   ├── generate-client.cs                  — выгрузка, сборка $ref, обрезка, генерация
  │   ├── yandex-market-openapi.trimmed.json  — результат обрезки (коммитится)
  │   └── LICENSE                             — BSD-3 спеки, копируется из specs/ при каждом запуске
  └── Neisvestney.Marketplaces.YandexMarket/
      ├── Generated/YandexMarketApiClient.g.cs  — вывод NSwag, один клиент
      ├── YandexMarketSerialization.cs          — partial-хуки: конвертеры (включая TimeOnly) и ReadResponseAsString
      ├── YandexMarketAuthHandler.cs            — DelegatingHandler, заголовок Api-Key
      ├── TimeOnlyConverter.cs                  — время суток "HH:mm" для полей format: time
      └── YandexMarketCredentials.cs            — YandexMarketCredentials + IYandexMarketCredentialsProvider
```

**Лицензия.** Спека Яндекс Маркета распространяется под BSD-3-Clause, поэтому это единственная площадка, у которой описания остаются: `StripDocumentation` не вызывается, XML-доки и обрезанная спека коммитятся, а рядом лежит `LICENSE` — условие BSD-3 на распространение. Скрипт кладёт полный текст лицензии с копирайтом в шапку `YandexMarketApiClient.g.cs`, а в обрезанную спеку — в стандартное поле `info.license`, потому что комментариев в JSON нет. Обрезанная спека сохраняется с читаемой кириллицей, а не `\uXXXX`.

**Источник.** Спека — репозиторий `yandex-market/yandex-market-partner-api` на GitHub: `openapi/openapi.yaml`, пути в `paths/*.yaml`, схемы по одной на файл в `components/{schemas,parameters,responses}/<Имя>.yaml`. `--fetch` качает архив ветки `main` и распаковывает его без корневой папки во временную `specs/yandex-market.staging/`. Только после полной распаковки она целиком заменяет `specs/yandex-market/`: так не остаются схемы, удалённые в апстриме, а упавшая распаковка не портит прежнее дерево. Без `LICENSE` в дереве скрипт выходит с кодом 1. Распакованный вид оставлен ради поиска по спеке.

```
dotnet run src/Marketplaces/YandexMarket/generator/generate-client.cs -- --fetch   # выгрузить, обрезать, сгенерировать
dotnet run src/Marketplaces/YandexMarket/generator/generate-client.cs              # обрезать и сгенерировать из specs/yandex-market/
```

**Сборка `$ref`.** Скрипт собирает многофайловую спеку в один документ: `$ref` путей встраиваются, а ссылка на `components/<раздел>/<Имя>.yaml` превращается в `#/components/<раздел>/<Имя>`. Ссылка другого вида роняет генерацию. Дальше конвейер тот же, что у Ozon: whitelist, обрезка, санитайзинг. Схемы в спеке уже именованные, поэтому позиционных имён NSwag не появляется.

**Whitelist** — `"МЕТОД /путь"`, как у WB. Флага `x-readonly-method` у Яндекса нет, поэтому скрипт допускает GET и `get*` по `operationId`, а также точечное исключение для `generateUnitedNettingReport`: оно создаёт задание чтения финансового отчёта. `binaryResponses` — операции, приводимые к `FileResponse` (`generateOrderLabels`). `reserved` не генерируется.

**Разметка описаний.** Описания содержат теги сайта документации: `{% note %}`, `{% cut %}`, `{% include … %}`, `{% if … %}`. Скрипт вычищает их до генерации. У `note` и `cut` заголовок в кавычках остаётся обычным текстом, остальные теги удаляются, а их содержимое сохраняется.

**Устаревшие параметры.** Параметр с `deprecated: true`, у которого `x-deprecation-config.replacement-field` указывает на объявленный рядом параметр (`from_date` → `fromDate`), вырезается. Иначе у метода было бы два аргумента на один фильтр. Устаревший параметр без замены остаётся.

**`format: time`.** Поля вроде `fromTime` — время суток строкой `"HH:MM"`. Скрипт генерирует их как `TimeOnly` (`TimeType = "System.TimeOnly"`). Встроенный конвертер System.Text.Json требует секунды, поэтому `YandexMarketApiClient` регистрирует свой `TimeOnlyConverter`: он читает `HH:mm` и `HH:mm:ss`, а пишет `HH:mm`, если секунд нет. Другое значение роняет ответ. Конвертер лежит в библиотеке YM, а не в `Shared`: такие поля есть только у Яндекса.

**Аутентификация.** Ключ идёт в заголовок `Api-Key`. В спеке он объявлен только как security scheme, не параметром операций; `YandexMarketAuthHandler` берёт его у `IYandexMarketCredentialsProvider`. `businessId` и `campaignId` остаются параметрами методов. Аккаунт WMS соответствует одной кампании YM, несколько кампаний одного бизнеса подключаются отдельными аккаунтами с общим ключом — см. [marketplaces-fulfillment-specification.md](marketplaces-fulfillment-specification.md#аккаунт-yandex-market).

### Клиент Avito

```
src/Marketplaces/Avito/
  ├── generator/
  │   ├── paths.whitelist.json          — операции по разделам + зарезервированные
  │   ├── generate-client.cs            — обрезка, починка спеки, слияние, генерация
  │   └── avito-openapi.trimmed.json    — результат обрезки (не коммитится)
  └── Neisvestney.Marketplaces.Avito/
      ├── Generated/AvitoApiClient.g.cs  — вывод NSwag, один клиент
      ├── Generated/AvitoHosts.g.cs      — базовый адрес API
      ├── AvitoSerialization.cs          — partial-хуки: конвертеры и ReadResponseAsString
      ├── AvitoAuthHandler.cs            — DelegatingHandler: OAuth-токен, повтор на 401
      ├── AvitoTokenCache.cs             — кэш токенов по ClientId (синглтон)
      └── AvitoCredentials.cs            — AvitoCredentials + IAvitoCredentialsProvider
```

**Источник.** Портал `www.avito.ru/developers/api-catalog` отвечает скриптам `403`/`429`, поэтому `--fetch` нет. Спека каждого раздела берётся из уже открытой вкладки портала: `fetch('/web/1/openapi/info/<slug>')`, поле `swagger` сохраняется как `specs/avito/<slug>.json`. Перезагружать вкладку нельзя: с нероссийского IP портал показывает баннер вместо каталога. В `specs/avito/` лежат все разделы, а не только нужные: расширение whitelist'а не требует снова открывать портал. Без нужного файла скрипт печатает эту инструкцию и выходит с кодом 1.

**Whitelist** — `sources` по разделам, как у WB. Все разделы обслуживает `https://api.avito.ru/`, а одного OAuth-токена хватает на все разделы. Поэтому клиент один, `AvitoApiClient`, и скрипт падает, если какой-то раздел объявит другой сервер. Флагов чтения у Avito нет, поэтому запись в клиент попадает только через ревью whitelist'а. `reserved` не генерируется.

**Починка спеки** (каждый шаг печатает, что поменял):

- описания вырезаются в каждом разделе **до** слияния: иначе разная формулировка одной и той же ошибки давала бы ложные коллизии;
- параметр `Authorization`, объявленный в каждой операции, и `security` операций вырезаются;
- операциям без `operationId` (stock-management) он синтезируется из метода и пути без сегментов версии: `POST /stock-management/1/info` → `postStockManagementInfo`. Дубль `operationId` после слияния роняет генерацию;
- из ключей путей вычищаются невидимые символы форматирования (U+200E в разделе auth);
- enum'ы Avito неполные, поэтому схемы enum'ов переписываются в обычные строки и числа;
- целые числа расширяются до `int64`: спека объявляет id объявлений как `int32`;
- кириллические буквы-двойники латиницы в именах свойств исправляются (`deliveryDateMaх` с кириллической `х` → `deliveryDateMax`). Если имя не сводится к ASCII такой заменой, генерация падает;
- вложенные inline-объекты выносятся в компоненты с именем «владелец + свойство» (`StocksInfoResultStocksItem`) вместо позиционных `Error2…Error5`.

**Аутентификация.** OAuth2 client credentials: `POST /token` с `client_id` и `client_secret` выдаёт `access_token` и `expires_in`. `AvitoAuthHandler` берёт учётку у `IAvitoCredentialsProvider`, токен — у `AvitoTokenCache`, и ставит `Authorization: Bearer`. Кэш регистрируется синглтоном: `IHttpClientFactory` пересоздаёт хендлеры каждые несколько минут, и кэш внутри хендлера запрашивал бы токен заново. На каждый `ClientId` один запрос токена за раз, параллельные запросы ждут его результат. Токен обновляется заранее, за меньшее из 5 минут и 10 % срока жизни. На любой `401` хендлер сбрасывает токен, если его ещё не заменил другой запрос, и повторяет запрос один раз. Повтор делается только для запроса без тела или с буферизованным телом (`ByteArrayContent` и наследники): поток второй раз не отправить. Без повтора токен всё равно сбрасывается, и следующий запрос получит новый. Срок жизни токена ограничен сутками. Запрос токена идёт через `base.SendAsync`, то есть через те же нижележащие хендлеры устойчивости. Ответ без `access_token`, даже со статусом 200, бросает `AvitoApiException` с телом ответа.

### Аутентификация и устойчивость

Заголовки `Client-Id` / `Api-Key` вырезаны из спецификации, поэтому подставляются транспортом. Один `HttpClient` обслуживает несколько аккаунтов, значит учётные данные нельзя фиксировать в `DefaultRequestHeaders`.

```
services.AddHttpClient<IOzonApiClient, OzonApiClient>(c =>
    {
        c.BaseAddress = new Uri(options.BaseUrl);
        c.Timeout = Timeout.InfiniteTimeSpan;
    })
    .AddHttpMessageHandler<OzonAuthHandler>()
    .AddStandardResilienceHandler(r =>
    {
        r.AttemptTimeout.Timeout = ozonTimeout;
        r.TotalRequestTimeout.Timeout = ozonTimeout * 3;   // + сумма пауз 429, см. ниже
        r.CircuitBreaker.SamplingDuration = ozonTimeout * 6;
        // ретраи 429, см. ниже
    });
```

`HttpClient.Timeout` **выключен**: он оборачивает весь пайплайн вместе с ретраями, и дефолтные 100 с обрывали бы серию ретраев раньше `TotalRequestTimeout` — срабатывает меньший из двух. Все таймауты — у хендлера. Настраивать их приходится явно, иначе действуют дефолты (10 с на попытку, 30 с суммарно), которые режут медленные ответы Ozon. Ограничение хендлера: `AttemptTimeout ≤ SamplingDuration / 2`, иначе валидация роняет приложение на старте.

`OzonAuthHandler` живёт в библиотеке клиента и про аккаунты WMS не знает: на каждый запрос он спрашивает учётку у `IOzonCredentialsProvider`. Серверная реализация `OzonRequestCredentials` (синглтон) берёт её из `MarketplaceRequestContext` и бросает `InvalidOperationException`, если вызов сделан вне `MarketplaceRequestContext.Use(...)`. Контекст — **синглтон поверх `AsyncLocal`**, а не scoped-сервис: `IHttpClientFactory` собирает и кеширует цепочки хендлеров в собственном DI-скоупе, поэтому scoped-контекст, внедрённый в хендлер, — **другой экземпляр**, не тот, в который писал провайдер. Ambient-значение долетает независимо от скоупов. Одна оговорка: **через `yield return` скоуп не живёт**. Запись в `AsyncLocal` протекает вниз по `await`'ам, но не наверх к вызывающему, а асинхронный итератор на каждом yield возвращает управление потребителю — следующий `MoveNextAsync` продолжает тело уже в его контексте, не выполняя присваивание повторно. Поэтому в `FetchCardsAsync` скоуп открывается не в начале метода, а вокруг каждого шага энумератора, иначе учётные данные видит только первая страница. Обычные `async`-методы с постраничным циклом (например `FetchWarehousesAsync`) этим не затронуты. Один `HttpClient` обслуживает несколько аккаунтов, значит фиксировать заголовки в `DefaultRequestHeaders` в любом случае нельзя.

`AddStandardResilienceHandler` (`Microsoft.Extensions.Http.Resilience`) даёт таймауты, ретраи с экспоненциальной задержкой и circuit breaker. Ozon отвечает `429` при превышении лимитов метода, и финансовые методы после этого отказывают ещё несколько секунд. Поэтому `429` ретраится отдельно от прочих транзиентных ошибок: `RateLimitRetryAttempts` (6) попыток с паузой `RateLimitRetryDelayMs` (2 с), удваивающейся на каждой следующей, — около двух минут в сумме, на столько же растёт `TotalRequestTimeout`. `Retry-After` длиннее очередной паузы побеждает её. Остальные ошибки ретраятся по умолчаниям хендлера (3 попытки, `Retry-After`, его же предикат транзиентности). Исключение — `/v1/finance/products/buyout` (`OzonClient.BuyoutReportPath`): его `429` держится десятки минут, поэтому не ретраится вовсе, а вызывающий код откладывает чтение до следующего прогона. Circuit breaker `429` не считает — это троттлинг, а не отказ площадки. Сверх этого сервис синхронизации выдерживает настраиваемую паузу между страницами.

Сгенерированный `OzonApiException` наружу модуля тоже не выходит: провайдер заворачивает его в провайдер-нейтральный `MarketplaceApiException` (`StatusCode`, усечённое до 2000 символов тело ответа, готовый набор `Args`). Ни сервис синхронизации, ни контроллер не ссылаются на сгенерированные типы.

По пути наружу каждый `catch (OzonApiException)` пишет полное необрезанное тело в лог через `ILogger.LogFailedResponse` (`Integrations/Ozon/OzonResponseLogging.cs`). Усечение до 2000 символов касается только копии, которая едет в `MarketplaceSyncRun.Error` и дальше в UI. Правило целиком — в [observability-specification.md](observability-specification.md#тела-ответов-маркетплейса).

### Новые пакеты

| Пакет | Куда | Назначение |
|-------|------|------------|
| `Microsoft.Extensions.Http.Resilience` | `ProjectWarehouse.Server.csproj` | Ретраи, таймауты, circuit breaker |
| `Quartz.Extensions.Hosting` | `ProjectWarehouse.Server.csproj` | Планировщик синхронизации |
| `NSwag.CodeGeneration.CSharp` | `Neisvestney.Marketplaces.Generator.csproj` | Генерация клиентов |
| `YamlDotNet` | `Neisvestney.Marketplaces.Generator.csproj` | Чтение YAML-спек (Wildberries, Yandex Market) |

Пакеты ядра в зависимости сервера и библиотек клиентов **не попадают**: на ядро ссылаются только скрипты генерации. Серверный проект собирается без них.

`IHttpClientFactory`, фоновых воркеров и Data Protection в проекте до этого не было — модуль вводит всё три.

---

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

**`OrderMarketplaceItem.MarketplaceCardId` — настоящий FK** `Guid? → MarketplaceCard (Restrict)`, а не строковая внешняя ссылка. Довод в пользу строки — «заказ может приехать с карточкой, которой ещё нет в WMS» — снимается правилом [«заказ с непривязанным товаром не синхронизируется»](marketplaces-orders-specification.md#непривязанные-товары-и-склады): к моменту создания заказа карточка гарантированно существует и привязана к каталогу. Строка вдобавок неоднозначна — `ExternalId` уникален только в рамках аккаунта.

### Грузоместо (`MarketplaceParcel`)

Физическое место отправления, которое уедет с отдельной этикеткой площадки. Что «место» означает у каждой площадки и чем оно отличается от коробки WMS — в [marketplaces-fulfillment-specification.md](marketplaces-fulfillment-specification.md#грузоместа).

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

`SkippedOrderInfo` — `{ PostingNumber, Reason, OfferIds[] }`, где `Reason` — тот же `ErrorCode`, что и в `AppFieldError` (`marketplaceOrderCardNotMapped`, `marketplaceOrderWarehouseNotMapped` или `marketplaceOrderDraftNotRefreshed` — черновик, который обнаружение этого прогона не встретило, см. [«Планировщик и запуск»](marketplaces-orders-specification.md#планировщик-и-запуск)). Список **ограничен первыми 100 записями**; сколько заказов пропущено всего, говорит `OrdersSkipped`. Без потолка прогон по магазину с неразобранным каталогом раздул бы одну строку таблицы на мегабайты, а UI всё равно не показывает больше сотни.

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

Внутри `All` ездит только то, за чем не нужно следить человеку. `Orders` — рабочий импорт FBS (перевод черновиков в работу), ручной и намеренно вне `All`, потому что при неразобранном каталоге он копит пропуски. `OrdersBackground` — обнаружение черновиков, догон статусов, импорт FBS мимо склада, импорт FBO и импорт возвратов: пропусков не даёт, входит в `All`, а `Orders` выполняет те же шаги, вставляя рабочий импорт после обнаружения и догона FBS. `Accruals` — [начисления](marketplaces-accruals-specification.md): входит в `All` последним шагом, отдельно от `OrdersBackground`, чтобы лимитированный финансовый метод не валил догон заказов. `OrdersBackfill` — разовый импорт истории за заданный период, вручную и вне `All`; начисления периода он читает тоже (см. [«Планировщик и запуск»](marketplaces-orders-specification.md#планировщик-и-запуск)).

`MarketplaceOrderStatus` — нормализованный набор состояний, схлопывать словарь площадки обязан **провайдер**, как это уже сделано для `MarketplaceWarehouseStatus`. Для Ozon FBS: `awaiting_packaging` → `AwaitingPackaging`; `awaiting_deliver` → `AwaitingDeliver`; `delivering`, `driver_pickup`, `sent_by_seller` → `Delivering`; `delivered` → `Delivered`; `cancelled`, `not_accepted` → `Cancelled`; `cancelled_from_split_pending` → `Split`; `arbitration`, `client_arbitration` → `Arbitration`; всё незнакомое → `Unknown` с `LogWarning`. Словарь FBO — подмножество этого: ни передачи перевозчику, ни арбитража, ни отказа при приёмке, ни разделения у него нет, а `awaiting_packaging` у FBO ложится в `AwaitingDeliver` — собирает площадка, и продавцу различать эти два состояния незачем. Смысл каждого значения и словари Yandex Market и Wildberries — в [marketplaces-fulfillment-specification.md](marketplaces-fulfillment-specification.md#нормализация).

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

`Restrict` на `MarketplaceParcel.LabelFileId` — общее правило подсистемы файлов ([data-files-specification.md](data-files-specification.md#правила-ondelete)): ссылка на `DataFile` всегда через настоящий FK и всегда `Restrict`, иначе сборщик мусора посчитает файл осиротевшим.

---

## Провайдер-абстракция

Сервис синхронизации не знает ни про Ozon, ни про NSwag. Он работает с провайдер-нейтральными моделями.

```
IMarketplaceProvider
├── MarketplaceType Type { get; }
├── MarketplaceCapabilities Capabilities { get; }
├── Task<CredentialsValidationResult> ValidateAsync(MarketplaceCredentials, ct)
├── Task<IReadOnlyList<ExternalWarehouse>> FetchWarehousesAsync(MarketplaceCredentials, ct)
├── IAsyncEnumerable<IReadOnlyList<ExternalCard>> FetchCardsAsync(MarketplaceCredentials, ct)
├── Task<ExternalSellerInfo> FetchSellerInfoAsync(MarketplaceCredentials, ct)
├── IAsyncEnumerable<IReadOnlyList<ExternalPosting>> FetchActivePostingsAsync(MarketplaceCredentials, ct)
├── Task<IReadOnlyList<ExternalPostingStatus>> FetchPostingStatusesAsync(MarketplaceCredentials, IReadOnlyList<string> postingNumbers, ct)
├── IAsyncEnumerable<IReadOnlyList<ExternalReturn>> FetchReturnsAsync(MarketplaceCredentials, ExternalReturnQuery, ct)
├── IAsyncEnumerable<IReadOnlyList<ExternalAccrual>> FetchAccrualsAsync(MarketplaceCredentials, DateOnly from, DateOnly to, ct)
└── Task<ExternalLabelDocument> FetchLabelDocumentAsync(MarketplaceCredentials, IReadOnlyList<string> postingNumbers, ct)

MarketplaceCredentials  — record (string? ClientId, string ApiKey)
ExternalWarehouse       — record (string ExternalId, string Name, MarketplaceWarehouseKind Kind,
                                  MarketplaceWarehouseStatus Status, string? RawStatus, string? Address)
ExternalCard            — record (string ExternalId, string? Sku, string OfferId, string Name,
                                  IReadOnlyList<string> Barcodes, string? ImageUrl,
                                  decimal? Price, string? Currency, bool IsArchived)

ExternalSellerInfo      — record (string? Name, string? LegalName, string? Inn,
                                  string? Ogrn, string? OwnershipForm)

ExternalPosting         — record (string PostingNumber, string? ExternalOrderNumber,
                                  MarketplaceOrderStatus Status, string? RawStatus, string? RawSubstatus,
                                  string? WarehouseExternalId, string? DeliveryMethodName,
                                  DateTime? ShipmentDate, DateTime? InProcessAt,
                                  string? TrackingNumber, int MultiBoxQty,
                                  ExternalCancellation? Cancellation,
                                  IReadOnlyList<ExternalPostingItem> Items,
                                  IReadOnlyList<ExternalParcel>? Parcels,
                                  ExternalPostingDates? Dates)

ExternalPostingDates    — record (DateTime? DeliveringAt, DateTime? ShipmentDateWithoutDelay,
                                  DateTime? DeliveryDateBegin, DateTime? DeliveryDateEnd)
                          все null у FBO

ExternalPostingItem     — record (string? Sku, string OfferId, string Name, int Quantity)

ExternalParcel          — record (string? ExternalId, string? Barcode,
                                  IReadOnlyList<ExternalParcelItem> Items)
ExternalParcelItem      — record (int ItemIndex, int? Quantity, int? PartIndex, int? PartCount)
                          ItemIndex — позиция в ExternalPosting.Items

ExternalPostingStatus   — record (string PostingNumber, MarketplaceOrderStatus Status,
                                  string? RawStatus, string? RawSubstatus, string? TrackingNumber,
                                  ExternalCancellation? Cancellation,
                                  IReadOnlyList<ExternalPostingItem> Items,
                                  ExternalPostingDates? Dates)

ExternalCancellation    — record (bool? CancelledAfterAssembly, MarketplaceCancellationType Type,
                                  string? RawType, string? Reason)
                          null у неотменённого отправления

ExternalLabelDocument   — record (bool IsReady, IReadOnlyList<string> PostingNumbers,
                                  string? ContentType, byte[]? Content,
                                  IReadOnlyList<ExternalLabelFailure> Unprinted,
                                  IReadOnlyList<ExternalLabelPage>? Pages)
ExternalLabelFailure    — record (string PostingNumber, string? Message)
ExternalLabelPage       — record (string PostingNumber, byte[] Content, LabelKind Kind, string? Barcode)
                          одностраничный PDF одного отправления; Barcode — номер с этикетки, если площадка его называет

ExternalReturn          — record: один вернувшийся экземпляр, поля MarketplaceReturn без связей
ExternalReturnQuery     — либо период по дате (StatusChanged | Returned), либо статус компенсации
ExternalAccrual         — record: начисление, уже разложенное на строки ExternalAccrualLine

MarketplaceCapabilities — флаги: Warehouses, Cards, Orders, Labels, StockPush, SellerInfo, Returns, Accruals,
                          Buyouts, Fbo, Supplies, ReversedSaleReturns
```

Ozon объявляет все флаги, кроме `StockPush`; Wildberries — `Warehouses`, `Cards`, `SellerInfo`, `Orders`, `Labels`, `Returns`, `Accruals`, `Supplies`, `ReversedSaleReturns`, `Fbo`. `Fbo` — у площадки есть отправления со своего склада: импорт FBO и догон их статусов (фоновый и в импорте истории) идут только у провайдера с этим флагом. `ReversedSaleReturns` — выкупленный и возвращённый товар площадка показывает отменённым отправлением, и отличает его от отказа только сторно продажи в журнале (см. [«Выкуп и возврат по сторно»](marketplaces-accruals-specification.md#выкуп-и-возврат-по-сторно)).

**`ExternalPostingItem` не несёт ссылки на карточку** — в отправлении нет `product_id` (см. раздел исходных данных). Разрешение позиции в `MarketplaceCard` по `Sku`, затем по `OfferId`, делает сервис синхронизации.

**`Parcels = null` — «площадка мест не сообщает»**, и сервис заводит одно место без содержимого. Так отвечает Ozon. Пустой список не допускается: отправления без мест не бывает. Содержимое места ссылается на позицию по индексу в `Items`, а не по `Sku`: место содержит строку отправления, а не товар, и ссылка по индексу не зависит от того, как площадка идентифицирует товар.

#### Неготовность этикетки — не ошибка

`ExternalLabelDocument.IsReady = false` — это **не ошибка**, а штатный ответ «площадка ещё не сформировала этикетку». Провайдер возвращает его вместо `MarketplaceApiException` в трёх случаях: `create` не завёл ни одного задания; задание так и не дошло до `completed` за отведённые опросы; площадка отклонила запрос текстом, который распознан как неготовность. Иначе временная неготовность выглядела бы как отказ интеграции.

**`IsReady = false` — приговор всей пачке, `Unprinted` — отдельным отправлениям.** Первое означает «детализации нет»: какое из отправлений тормозит, из ответа не видно. Второе приходит вместе с `IsReady = true` и готовыми страницами остальных — площадка сама назвала тех, кого не напечатала, и перезапрашивать из-за них всю пачку незачем.

Распознавание живёт в одном общем хелпере (`OzonLabelHeuristics`), потому что Ozon сообщает о неготовности **двумя способами**: и как статус задания, и как отказ 400/409 с текстом — `The next postings aren't ready`, `NO_POSTINGS_FOR_BATCH_DOWNLOAD`.

Опрос задания короткий: `LabelPollAttempts` (6) попыток через `LabelPollDelayMs` (1500 мс). Ozon рекомендует запрашивать этикетку через 45–60 секунд после сборки отправления, но задание по уже собранному отправлению доходит до `completed` за пару секунд, поэтому запрос не держится открытым — не успело, значит вызывающая сторона повторит.

Формат ответа у площадок разный. Ozon отдаёт PDF на всю пачку — он едет в `Content` с `ContentType`, и страницы отправлениям сопоставляет сервис. Wildberries отдаёт по стикеру на задание, PNG 58×40 в base64. Провайдер сам заворачивает каждый в одностраничный PDF (`LabelPdfComposer.FromImage`) и кладёт в `Pages` с номером задания и `LabelKind.WildberriesSticker`. Такая страница уже привязана к отправлению, по тексту ничего не сопоставляется, а задание без страницы — то, которое площадка не напечатала. Стикер, который не раскодировался или не собрался в PDF, провайдер называет в `Unreadable` вместе с причиной, и сервис помечает такое задание `MarketplaceLabelFormatChanged` с этой причиной, остальные страницы пачки сохраняются.

**PDF пачки отдаётся целиком, а не по отправлению.** Первоначально контракт задумывался как `IReadOnlyList<ExternalLabel>` — по записи на отправление, — но это заставило бы провайдера резать PDF, то есть тащить туда PDFsharp, хотя та же спецификация помещает нарезку и пачки в сервис. Провайдер отвечает ровно за то, что вернула площадка; страницы отправлениям сопоставляет сервис — см. [«Получение этикеток»](marketplaces-orders-specification.md#получение-этикеток).

Все поля `ExternalSellerInfo` необязательные: площадка может отдавать лишь часть реквизитов, а у самозанятого нет ОГРН. `FetchSellerInfoAsync` вызывается только у провайдеров, объявивших флаг `SellerInfo`.

`IMarketplaceProviderRegistry.Get(MarketplaceType)` резолвит провайдера. `Capabilities` управляет UI: аккаунт без флага `Orders` не предлагается в модалке синхронизации заказов, без флага `Labels` — не даёт скачивать этикетки.

Различия площадок закрываются на уровне провайдера, а не схемы:

- **Форма учётных данных.** Ozon требует `ClientId` + `ApiKey`, Wildberries — только токен. Провайдер объявляет `RequiresClientId`; валидация запроса опирается на это, поле `ExternalClientId` в БД остаётся `null` для WB.
- **Пагинация.** Обе стратегии Ozon (`cursor`, `last_id`) и любая другая скрыты за `IAsyncEnumerable`.
- **Идентификаторы.** `ExternalId` — всегда `string`, хотя Ozon отдаёт `int64`. Это исключает миграцию, когда следующая площадка использует GUID или строковый nmID.

Возврат `IAsyncEnumerable` пакетами (а не одного списка) обязателен: у продавца могут быть десятки тысяч карточек, и держать их все в памяти не нужно — сервис синхронизации обрабатывает и сохраняет постранично.

---

## Алгоритм синхронизации

### Общие правила

- **Работа выполняется вне запроса.** `POST /sync` отвечает `202` сразу, поэтому синхронизация идёт через очередь + `BackgroundService` + advisory-лок PostgreSQL — общий паттерн проекта, описанный в [backend-patterns.md](backend-patterns.md#background-work-queue--worker--advisory-lock) (`MarketplaceSyncQueue` ёмкостью 200, `MarketplaceSyncWorker`, лок по хэшу `MarketplaceAccountId`).
- Один активный запуск на аккаунт: при занятом локе запрос получает `409 marketplaceSyncAlreadyRunning`. Запуск, зависший в `Running` после падения процесса, снимается реконсиляцией при старте с кодом `marketplaceSyncInterrupted` — вместе с откатом денормализованной сводки аккаунта (`LastSyncStatus`, `LastSyncError`, `LastSyncAt`).
- Запуск создаёт `MarketplaceSyncRun` в статусе `Running` с `QueuedAt` в отдельной транзакции и коммитит её сразу — прогресс должен быть виден в UI до окончания работы. Отдельного статуса очереди нет: запуск ждёт в очереди, пока `Running` и `StartedAt == null`. `StartedAt` воркер проставляет первым делом в `RunAsync`, сохраняет и шлёт progress-событие. Длительность в истории считается от `StartedAt`, отсечки «обновлено за этот запуск» (архивация карточек, догон статусов заказов) — тоже от него: изменения, пришедшие, пока запуск стоял в очереди, к этому запуску не относятся.
- Ошибка провайдера переводит запуск в `Failed`, пишет сообщение в `Error` и `MarketplaceAccount.LastSyncError`. Уже сохранённые страницы не откатываются: частичная синхронизация полезнее полного отката.
- Синхронизация **не пишет в changelog** — тысячи автоматических изменений затопили бы журнал. В журнал попадает только итог (`sync.finished` на аккаунте) и ручные действия пользователя.

### Реквизиты продавца

Выполняется **первым шагом любого запуска и вне зависимости от `Scope`** — это один дешёвый запрос, и именно он даёт аккаунту имя. Шаг пропускается, если провайдер не объявил флаг `SellerInfo`.

1. `FetchSellerInfoAsync` → `MarketplaceAccount.Name`, `CompanyLegalName`, `Inn`, `Ogrn`, `OwnershipForm`.
2. Пустое `name` от маркетплейса **не перезаписывает** текущее — иначе аккаунт пропал бы из всех списков.
3. Остальные реквизиты пишутся как есть, включая `null`: реквизит, исчезнувший у продавца, должен исчезнуть и в WMS.

4. Привязка к организации по `Inn` — `IOrganizationService.LinkByInnAsync`, см. [organizations-specification.md](organizations-specification.md#привязка-аккаунтов).

Изменения реквизитов и привязки попадают в changelog как диф `sync.finished` на аккаунте — отдельного действия для них нет.

### Склады

1. `FetchWarehousesAsync` — полный список (складов у продавца единицы, пагинация исчерпывается за один-два запроса).
2. Upsert по `(MarketplaceAccountId, ExternalId)`: обновляются `Name`, `Kind`, `Status`, `ExternalStatus`, `Address`, `SyncedAt`.

   `Status` — площадко-независимое состояние (`Active` / `Inactive` / `Unavailable`), схлопывание словаря площадки делает провайдер, а не сервис синхронизации: `ExternalWarehouse` приезжает уже с нормализованным `Status` и сырым `RawStatus`. Для Ozon: `created` → `Active`, `disabled` → `Inactive`, всё остальное (`new`, `disabled_due_to_limit`, `blocked`, `error`, незнакомое, `null`) → `Unavailable`. Поэтому `Unavailable = 0` — незнакомый статус не должен выглядеть рабочим складом. Статус вне известного словаря пишется в лог `LogWarning` — иначе расширение словаря площадкой прошло бы незамеченным.
3. Склады, не встреченные в выдаче, получают `IsArchived = true`. Удаления нет — архивный склад может быть привязан к `Warehouse`, и удаление порвало бы привязку.
4. Ранее заархивированный склад, снова появившийся в выдаче, получает `IsArchived = false` с сохранением привязки.

**Привязка `WarehouseId` синхронизацией никогда не трогается** — это ручное действие администратора.

### Карточки

1. `/v3/product/list`, страницы по 1000, курсор `last_id` — собираются `product_id`.
2. Каждая страница идентификаторов догружается через `/v3/product/info/list` пакетом до 1000.
3. Пакет уходит в upsert по `(MarketplaceAccountId, ExternalId)`; счётчики `CardsCreated` / `CardsUpdated` инкрементируются.
4. Карточки, не встреченные за запуск, помечаются `IsArchived = true` (сравнение по `SyncedAt < StartedAt` в рамках аккаунта).
5. Для новых карточек с `CatalogItemId == null` выполняется автосопоставление.

Обновление карточки **никогда не сбрасывает `CatalogItemId` и `MappingSource`** — маппинг живёт независимо от данных карточки.

### Склады, остатки и карточки Yandex Market

Данные YM синхронизирует провайдер `YandexMarketMarketplaceProvider`. Аккаунт YM — одна
кампания (см. [«Аккаунт Yandex Market»](marketplaces-fulfillment-specification.md#аккаунт-yandex-market)).

**Склады.** `POST /v2/businesses/{businessId}/warehouses` отдаёт склады всего бизнеса; у кампании ровно один
склад, и каждый склад несёт свой `campaignId`. Пагинация складов — не больше 30 записей на страницу;
курсор `pageToken` читается до конца выдачи, аккаунт берёт только склады своей кампании. Полей у склада четыре —
`id`, `name`, `campaignId`, `express`:

| Поле `MarketplaceWarehouse` | Значение |
|---|---|
| `ExternalId` | `id` |
| `Kind` | `express` → `Express`, иначе `Fbs` |
| `Status` | `Active`: статуса площадка не сообщает, а склад в выдаче работает; пропавший склад архивируется общим правилом |
| `ExternalStatus`, `Address` | `null` |

Для FBY провайдер возвращает пустой список без запроса складов продавца: этот метод не обслуживает FBY.
Справочник фулфилмент-складов Маркета в WMS не импортируется, внешним отправлениям FBO привязка склада не нужна.

**Остатки.** `POST /v3/businesses/{businessId}/offers/stocks` требует `partnerWarehouseId` и без него отвечает
`400`, поэтому остатки читаются по складу аккаунта. Страница до 100 позиций, курсор `page_token`, лимит — 500
запросов в минуту. Остаток позиции — `stocks[] {type, count}` с типами `FIT` (доступен) и `FREEZE`
(зарезервирован); позиция без остатков приходит с пустым `stocks`. Метод работает, только если в кабинете нет
групп складов; иначе остатки читаются `POST /v2/campaigns/{campaignId}/offers/stocks`.

**Карточки.** `POST /v2/businesses/{businessId}/offer-mappings` отдаёт карточки **бизнеса**, а не кампании:
одна и та же карточка общая для всех кампаний, её состояние в каждой — `offer.campaigns[] {campaignId, status}`.
Каждый аккаунт YM хранит все карточки бизнеса, поэтому две подключённые кампании одного бизнеса держат по
одинаковому набору `MarketplaceCard`, и каждый сопоставляется отдельно. Страница до 100 карточек (больший
`limit` молча урезается), курсор `page_token`.

| Поле `MarketplaceCard` | Значение |
|---|---|
| `ExternalId`, `OfferId` | `offer.offerId` — отдельного id товара у YM нет |
| `Sku` | `mapping.marketSku` |
| `Name` | `offer.name` |
| `Barcodes` | `offer.barcodes`; бывает пустым |
| `PrimaryImageUrl` | `offer.pictures[0]` |
| `Price`, `CurrencyCode` | `offer.basicPrice` |
| `IsArchived` | `offer.archived`, или статус своей кампании `ARCHIVED`, или своей кампании нет в `campaigns[]` |

Прочие статусы кампании (`PUBLISHED`, `CHECKING`, `NO_STOCKS`, `DISABLED_AUTOMATICALLY`,
`DISABLED_BY_PARTNER`, `REJECTED_BY_MARKET`, `NO_CARD`, `CREATING_CARD`, `READY_FOR_PUBLICATION`) карточку не
архивируют: это исправимое состояние, и заказы по такой карточке приходят. Поле `offer.archived` площадка присылает
не у всех карточек; отсутствие значит `false`.

Штрихкоды карточек, перенесённых с Ozon, — штрихкоды Ozon (`OZN…`): автосопоставление по штрихкоду находит те же
позиции каталога, что у аккаунта Ozon.

### Остатки и карточки Avito

Не реализовано. Методы сверены с боевым кабинетом. Аккаунт Avito — весь профиль (см.
[«Аккаунт Avito»](marketplaces-fulfillment-specification.md#аккаунт-avito)).

**Склады.** В разделах `item` и `stock-management` склада нет: остаток живёт на объявлении.

**Карточки** — объявления профиля. `GET /core/v1/items` без `status` отдаёт только активные; закрытые
читаются с `status=old,removed,blocked,rejected`. `per_page` — до 100 включительно, на 101 площадка отвечает
`400` с текстом «must be less than 100». Конец выдачи — пустая страница. У объявления в списке только `id`,
`title`, `price`, `status`, `category {id, name}`, `address`, `url`: ни штрихкодов, ни картинок, ни артикула.

**Идентификатор продавца** — ID объявления в файле Автозагрузки: `autoload_item_id` в
`GET /core/v1/accounts/{user_id}/items/{item_id}/` или пакетом — `GET /autoload/v2/items/ad_ids?query=<id,id,…>`
(`items[] {ad_id, avito_id}`; 148 объявлений одним запросом проходят). У объявления, поданного не через
Автозагрузку, `ad_id = null`. Артикулы в сверенном кабинете пишут префикс то латинской, то кириллической «а»
(`a12`, `а12`), поэтому точное сравнение с артикулом каталога промахивается. После замены букв-двойников артикулы
кабинета не совпадают друг с другом.

**Остатки.** `POST /stock-management/1/info` — `item_ids` **до 10** в запросе, как в описании метода; схема
объявляет `maxItems: 500`, но на 11 id площадка отвечает `500` «Что-то пошло не так», а не `400`. Лимит — 100
запросов в минуту. Поля ответа — `snake_case`, как в схеме: `stocks[] {item_id, quantity, is_multiple,
is_unlimited, is_out_of_stock}`; `quantity` — доступное количество за вычетом брони. Закрытые объявления
(`old`) тоже отдают остаток.

### Склады, остатки и карточки Wildberries

Склады и карточки синхронизируются `WildberriesMarketplaceProvider`, остатки не читаются. Методы сверены с
боевым кабинетом. Аккаунт WB — весь кабинет продавца (см.
[«Аккаунт Wildberries»](marketplaces-fulfillment-specification.md#аккаунт-wildberries)).

**Реквизиты продавца** — `GET /api/v1/seller-info` (`common-api`): `Name` — `tradeMark`, иначе `name`;
`LegalName` — `name`, `Inn` — `tin`. ОГРН и форма собственности площадка не отдаёт. Тот же вызов проверяет токен:
`401`/`403` — `marketplaceCredentialsInvalid`.

**Склады** — склады продавца, `GET /api/v3/warehouses`, без пагинации: `id`, `name`, `officeId`, `cargoType`,
`deliveryType`, `isDeleting`, `isProcessing`. Остатки и задания FBS живут на складе с `deliveryType = 1`.
`Kind`: `1` → `Fbs`, `2` (DBS) и `6` (EDBS) → `Rfbs`, прочее → `Unknown`. `isDeleting = true` → `Inactive` с
`RawStatus = deleting`, иначе `Active`. В сверенном кабинете синхронизация заводит два склада: FBS и DBS.

**Карточки** — `POST /content/v2/get/cards/list` (`content-api`), курсор `{limit ≤ 100, updatedAt, nmID}` из
ответа, конец — `cursor.total` меньше `limit`. Запрос уходит без `filter`: так отдаются все карточки. Карточка —
`nmID` (артикул WB), `imtID` (склейка карточек), `vendorCode` (артикул продавца), `title`, `brand`,
`subjectName`, `dimensions`, `needKiz`, `photos`, `sizes[] {chrtID, techSize, wbSize, skus[]}`. В сверенном
кабинете у каждой из 381 карточки основной выдачи один размер с одним штрихкодом, а 10 склеек объединяют несколько
карточек. Единица остатка и задания — размер (`chrtID`), поэтому `MarketplaceCard` заводится на каждый размер:

| Поле `MarketplaceCard` | Значение |
|---|---|
| `ExternalId`, `Sku` | `sizes[].chrtID` |
| `OfferId` | `vendorCode` |
| `Name` | `title` (у пустого — `vendorCode`), плюс ` (techSize)`, если размер не пустой и не `0` — так WB пишет товар без размеров |
| `Barcodes` | `sizes[].skus` |
| `PrimaryImageUrl` | `photos[0].big` |
| `Price`, `CurrencyCode` | не заполняются |

**Архивность** — корзина: `POST /content/v2/get/cards/trash` с тем же курсором (`trashedAt` вместо `updatedAt`)
читается после основной выдачи, её карточки приезжают с `IsArchived = true`. Названия у карточки в корзине нет,
её называет `vendorCode`. Между страницами — пауза `PageDelayMs`.

В сверенном кабинете синхронизация заводит 398 карточек-размеров, правила автосопоставления разбирают 330
из них.

**Остатки** — `POST /api/v3/stocks/{warehouseId}` с `chrtIds` до 1000, ответ `stocks[] {chrtId, sku, amount}`.
Ответ отдаёт не все запрошенные размеры: на 381 `chrtID` — 293 строки, из них 5 с `amount = 0`, на складе DBS —
5 строк с нулём. Отсутствие строки читается как «остатка нет», а не как ошибка; отличается ли оно от нуля для
площадки, не проверено. Остатки — по складу продавца, отдельно на каждый склад.

### Правило автосопоставления (`MarketplaceAutoMapRule`)

```
MarketplaceAutoMapRule : IHasIdentity
├── Id             — Guid
├── Field          — MarketplaceCardField (OfferId | Sku | ExternalId | Name | Barcode)
├── Operator       — MarketplaceRuleOperator (Equals | Contains | StartsWith | EndsWith | Regex)
├── Value          — string, значение или шаблон
├── CatalogItemId  — Guid → CatalogItem (Restrict) — целевой товар
├── IsEnabled      — bool
├── Priority       — int, больше — применяется раньше
├── CreatedAt      — DateTime
└── UpdatedAt      — DateTime

Индексы: (IsEnabled, Priority DESC), (CatalogItemId)
```

Правила **глобальные**: один набор на всё приложение, никакой привязки к аккаунту или площадке. Условие проверяется по одному полю карточки; `Field = Barcode` означает «совпал хотя бы один штрихкод». Сравнение строк — `OrdinalIgnoreCase`, для `Regex` — `IgnoreCase | CultureInvariant`.

`Restrict` на `CatalogItem` умышленный: удалённый товар оставил бы правило указывающим в пустоту.

### Автосопоставление

При синхронизации применяется только к карточкам с `CatalogItemId == null`: существующая привязка не перезаписывается. Перебить её можно только ручным запуском (см. ниже).

1. **По правилу.** Активные (`IsEnabled`) правила перебираются по убыванию `Priority`, затем по `Id`; первое подошедшее выигрывает и даёт `MappingSource = Rule` с товаром из правила. Правила проверяются раньше эвристик: правило — решение человека, эвристика — догадка.
2. **По артикулу.** `OfferId` сравнивается с `CatalogItem.Article` без учёта регистра. Кандидаты фильтруются: `IsArchived == false` и `Type ∈ { Standard, Unit, Bundle, Variation }`. Ровно один кандидат → привязка с `MappingSource = AutoOfferId`.
3. **По штрихкоду.** Если по артикулу совпадения нет — любой из `Barcodes` карточки сравнивается с `CatalogItem.Barcode`. Ровно один кандидат → `MappingSource = AutoBarcode`.
4. Ноль кандидатов или больше одного → карточка остаётся несопоставленной. Неоднозначность разрешает человек.

Автосопоставление по штрихкоду до `Variation` и `Bundle` не дотягивается — кандидаты фильтруются явным `Type ∈ { Standard, Unit }`. По соглашению `Barcode` у этих типов не заполняется (см. [items-specification.md](items-specification.md#fields-by-type)), но **схема этого не гарантирует**: `CatalogItem.Barcode` — обычная nullable-строка у всех пяти типов, ограничение нигде не enforced. Полагаться на `null` нельзя, поэтому фильтр по типу задаётся явно. Карточка, за которой стоит вариация, сопоставляется либо по артикулу самой вариации, либо вручную.

Аналогично `Article`: он **non-nullable у всех типов**, null-проверок при сравнении с `OfferId` не требуется.

Отдельный риск неоднозначности: если артикул вариации совпадает с артикулом одного из её же членов, кандидатов окажется два и автосопоставление корректно откажется выбирать. Это сознательное поведение — угадывание уровня привязки здесь дороже ручного разбора.

Правило, чей целевой товар сменил `Type` на недопустимый, из набора выпадает — карточка едет дальше по цепочке. Архивность целевого товара правило не отключает: оно применяется и сохраняется так же, как с активным товаром, — это явное решение человека, в отличие от эвристик по артикулу и штрихкоду, которые архивные позиции не рассматривают. Регулярное выражение компилируется один раз на прогон; таймаут матчинга — 200 мс, срабатывание считается «не совпало» и пишется в лог предупреждением, чтобы один злой шаблон не останавливал синхронизацию аккаунта.

#### Ручной запуск

`POST /accounts/cards/auto-map` прогоняет ту же цепочку (правило → артикул → штрихкод) по всем активным карточкам выбранных аккаунтов (от 1 до 50). Тело — `AutoMapCardsRequest`:

| Флаг | Действие |
|------|----------|
| `overwriteAuto` | В прогон попадают карточки, привязанные автоматически (`Rule`, `AutoOfferId`, `AutoBarcode`) |
| `overwriteManual` | В прогон попадают карточки, привязанные вручную. Привязка без `MappingSource` считается ручной — никто не поручится, что её поставила эвристика |
| `clearUnmatched` | Карточка из перебиваемых, для которой не нашлось однозначного совпадения, теряет привязку. Без флага она сохраняет старую |
| `dryRun` | Изменения вычисляются, но не сохраняются |

Несопоставленные карточки в прогоне всегда, архивные — никогда. Совпадение с тем же товаром изменением не считается, даже если его нашла другая эвристика: `MappingSource` при этом не меняется.

План строит `IMarketplaceSyncService.PlanAutoMapAsync` — он ничего не пишет и возвращает список `MarketplaceAutoMapChange` (карточка, старая и новая привязка). Пробный и настоящий прогоны строятся одним и тем же расчётом; настоящий пересчитывает план заново, поэтому изменения, сделанные между ними, в него попадут. При настоящем прогоне контроллер применяет изменения и пишет **одну запись журнала на аккаунт**: `MarketplaceAccount` + его `Id`, действие `mapping.auto`, `actionData` — `{ matched, cleared, overwriteAuto, overwriteManual, clearUnmatched }`. До и после в записи — `MarketplaceCardMappingsSnapshot` только с изменившимися карточками (`offerId`, товар, артикул, источник); лимит различий для этой записи снят, чтобы диф большого прогона не обрезался. Отдельных записей на карточки ручной запуск не пишет.

Ответ `AutoMapCardsResponse`: `mapped` (было без привязки → привязано), `cleared` (привязка сброшена), `remaining` (активных несопоставленных карточек в выбранных аккаунтах после применения) и `items` — только изменившиеся карточки, упорядоченные по аккаунту и `offerId`, со старым и новым товаром и источником. Неизвестный id аккаунта отклоняет весь запрос с 404 `marketplaceAccountNotFound`.

Каждая мутация правила пишет запись журнала на само правило (`MarketplaceAutoMapRule` + его `Id`) и **дополнительно** публикует `entityChanged` на набор — `MarketplaceAutoMapRules` с пустым `Guid`. Событие журнала адресовано одному правилу, а страница смотрит за набором целиком, поэтому без явной публикации она бы о правке не узнала.

Набор зарегистрирован в `EntityAccessRegistry` как `SimpleAccessRule<MarketplaceAutoMapRule>` под типом `MarketplaceAutoMapRules` с правами `integrations.view` / `integrations.map`. Без правила `acquire` блокировки отдавал бы 403: тип без записи в реестре недоступен по умолчанию. Сингуляр `MarketplaceAutoMapRule` в реестре не заводится — он только ключ журнала, за ним никто не наблюдает.

### Допустимые цели маппинга

| Тип `CatalogItem` | Можно привязать карточку | Почему |
|-------------------|--------------------------|--------|
| `Standard` | ✓ | Обычный товар |
| `Unit` | ✓ | Сериализованный товар |
| `Bundle` | ✓ | Комплект, продающийся одной карточкой |
| `Variation` | ✓ | Одна карточка маркетплейса покрывает несколько взаимозаменяемых позиций каталога |
| `ProductGroup` | — | Виртуальная группа; не является компонентом заказа |

Набор совпадает с допустимыми типами `OrderBoxComponent` (см. [orders-specification.md](orders-specification.md)) — это не совпадение: из привязки карточки в итоге вырастает состав заказа. Нарушение → `422 marketplaceCardMappingTypeNotAllowed`.

**Почему `Variation` допустима.** Один и тот же товар часто продаётся под единственной карточкой, хотя на складе лежит несколькими ревизиями — сменилась упаковка, поставщик, партия. Для покупателя это один SKU, для склада — разные `CatalogItem`. Привязка карточки к `Variation` описывает ровно это: карточка задаёт *набор допустимых позиций*, а какая именно ревизия ушла — решается при сборке.

Новой механики это не требует. `Variation` уже допустимый тип `OrderBoxComponent`, а `AssemblyFulfillment.ResolvedCatalogItemId` уже хранит позицию, по которой реально двигались остатки: сборщик выбирает конкретный вариант из ячейки, сервер проверяет его членство в вариации. Разрешение варианта происходит в момент фулфилмента, а не в момент маппинга, — маркетплейсу знать о ревизиях не нужно.

> **Ограничение:** сама `Variation` в остатках не лежит — в инвентарь попадают только `Standard` и `Unit`. Поэтому карточка, привязанная к `Variation`, не имеет собственного остатка; для будущей выгрузки остатков он считается **суммой остатков по членам вариации**.

### Архивная позиция каталога

Установить привязку на архивную позицию нельзя — `422 marketplaceCardMappingArchivedItem`. Но позиция может уйти в архив уже после того, как привязка сделана, и тогда привязка **сохраняется**: рвать её автоматически нельзя, иначе разархивация товара молча потеряла бы ручную работу пользователя.

Вместо этого такая карточка помечается в списке чипом «Привязана к архивному товару». Признак вычисляемый, не хранимый:

```csharp
[Projectable]
public bool IsMappedToArchivedItem => CatalogItem != null && CatalogItem.IsArchived;
```

Фильтр состояния привязки на вкладке «Карточки» получает соответствующее значение — устаревшие привязки должны находиться одним кликом, а не листанием всего списка.

### Планировщик

Quartz регистрируется с in-memory хранилищем задач — согласуется с текущим однонодовым допущением проекта (`SecurityVersionStore` уже документирован как не multi-instance safe).

Одна задача `MarketplaceSyncScanJob` с `[DisallowConcurrentExecution]` запускается по фиксированному крону (по умолчанию раз в минуту) и выбирает аккаунты, у которых `IsActive == true` и `LastSyncAt + SyncIntervalMinutes <= now`, после чего ставит им синхронизацию `Scope = All` — то есть склады, карточки и догон статусов заказов.

Сканирующая задача выбрана вместо триггера на аккаунт намеренно: не нужно мутировать расписание планировщика при каждом изменении `SyncIntervalMinutes`, а перезапуск приложения не теряет расписание.

---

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
| `GET` | `/accounts/{id}/cards` | `integrations.view` | Карточки (поиск, `catalogItemIds` — привязанные к любой из позиций, `mappingState` = `all`/`unmapped`/`mapped`/`archivedItem`, `includeArchived`) |
| `PUT` | `/cards/{id}/mapping` | `integrations.map` | Привязка карточки, `{ catalogItemId, isMarkedArchived }`, `catalogItemId: null` — снять привязку |
| `POST` | `/accounts/cards/auto-map` | `integrations.map` | Автосопоставление по нескольким аккаунтам с режимами перезаписи и пробным прогоном (см. «Ручной запуск») |
| `GET` | `/auto-map-rules` | `integrations.view` | Правила автосопоставления в порядке применения (`priority` по убыванию), без пагинации; `searchString` ищет по значению правила, имени и артикулу товара |
| `POST` | `/auto-map-rules` | `integrations.map` | Создание правила |
| `PUT` | `/auto-map-rules/{id}` | `integrations.map` | Изменение правила |
| `DELETE` | `/auto-map-rules/{id}` | `integrations.map` | Удаление правила, `204`. Сопоставленные им карточки сохраняют привязку |
| `GET` | `/accounts/unmapped-count` | `integrations.view` | `{ count }` несопоставленных карточек по всем активным аккаунтам — источник данных для бейджа в сайдбаре |
| `GET` | `/accounts/order-sync-targets` | `integrations.sync` | Аккаунты, доступные для синхронизации заказов, — источник данных для модалки |
| `POST` | `/accounts/sync-orders` | `integrations.sync` | Запуск синхронизации заказов по нескольким аккаунтам, тело `{ accountIds }` → `202` |
| `GET` | `/sync-runs` | `integrations.view` | Прогоны по списку идентификаторов, `?ids=` — один опрос на всю модалку |

Этикетки живут в контроллере заказов, а не интеграций, — они запрашиваются из списка заказов и скоупятся по складу вместе с остальными операциями над заказами:

| Метод | Путь | Право | Назначение |
|-------|------|-------|------------|
| `POST` | `api/orders/labels` | `orders.view` / `orders.view_assigned` | Склеенный PDF этикеток по `{ orderIds, grouping }` |

### Права

Семейство `Integrations.*` (`view` / `edit` / `map` / `sync`) и обоснование разделения — в [permissions.md](permissions.md). Ниже только то, что специфично для этого модуля.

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

Коды этой секции персистятся **числом** в jsonb-колонках `Error`, `LastSyncError` и `SkippedOrders`, поэтому их значения запиннены — см. [«Enums: pinned values, free ordering»](backend-patterns.md#enums-pinned-values-free-ordering).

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

---

## Фронтенд

Фронтенд — см. frontend-components.md. Здесь только то, что задаёт контракт, а не вёрстку.

`MarketplaceCapabilities` — **`[Flags]`**, и `JsonStringEnumConverter` шлёт комбинацию одной строкой
(`"warehouses, cards, sellerInfo"`), тогда как сгенерированный TS-тип — union одиночных значений. Сравнивать
через `===` нельзя; клиент разбирает строку. Если понадобится честная типизация — отдавать список строк из DTO.

`lastSyncError` и `syncRun.error` приходят как `AppFieldError` (`{ code, detail, args? }`) — тот же тип, что
внутри `AppProblemDetails`. Текст берётся по `code` + `args`; поле `detail` англоязычное и в UI не показывается.

Форма учётных данных зависит от площадки: `MARKETPLACE_REQUIRES_CLIENT_ID` (`marketplaceUtils.ts`) прячет поле
`Client-Id` у Wildberries и Яндекс Маркета; форма шлёт `clientId: null`. Подпись ключа берётся из
`MARKETPLACE_API_KEY_LABELS`. Подключение YM требует загрузить доступные кампании по ключу и явно выбрать кампанию FBS или FBY; модель видна в списке и обзоре аккаунта.
Список относится к конкретному ключу: после его изменения выбор недействителен. Кампанию аккаунта менять нельзя;
смена ключа проверяет доступ к сохранённой кампании и бизнесу. Уникальный индекс запрещает подключить кампанию дважды.

Список scope'ов синхронизации на странице аккаунта — `all`, `warehouses`, `cards`, `ordersBackground`. `orders`
в нём намеренно **нет**: импорт отправлений запускается со страницы FBS, где видно его итог; в коде рядом стоит
комментарий, иначе это «починят».

---

## Базовый флоу пользователя

### Шаг 1 — Подключение магазина

1. Администратор открывает «Маркетплейсы» → «Подключить магазин».
2. Выбирает площадку, вводит ключ (`Client-Id` и `Api-Key` у Ozon, токен у Wildberries, `Api-Key` у Яндекс Маркета), короткое название и интервал синхронизации. Для Яндекс Маркета загружает список доступных кампаний FBS и FBY и выбирает магазин.
3. Нажимает «Проверить подключение» — бэкенд дёргает у Ozon `/v2/warehouse/list` с `limit = 1`, у Wildberries — `/api/v1/seller-info`. Успех подтверждается зелёной плашкой, ошибка — `marketplaceCredentialsInvalid` с текстом от маркетплейса.
4. Сохраняет. Ключ шифруется, наружу больше не отдаётся — в интерфейсе видна только маска `••••1234`.

### Шаг 2 — Первая синхронизация

1. Сразу после создания аккаунта автоматически запускается синхронизация со `scope = All`.
2. На карточке аккаунта видны статус `Running` и живые счётчики: складов, карточек создано/обновлено, автосопоставлено.
3. По завершении статус меняется на «Синхронизировано», проставляется время последней синхронизации.

### Шаг 3 — Привязка складов

1. Вкладка «Склады»: таблица складов Ozon — название, тип (FBS/rFBS/Express), статус, колонка «Склад WMS».
2. Администратор в каждой строке выбирает склад проекта. Привязка сохраняется сразу, без отдельной кнопки.
3. Непривязанные склады подсвечены предупреждением: без привязки будущая синхронизация заказов не сможет определить, на каком складе собирается заказ.

### Шаг 4 — Привязка карточек

1. Вкладка «Карточки»: таблица с изображением, названием, артикулом (`offer_id`), SKU, колонкой «Позиция каталога».
2. Фильтр по состоянию привязки — «Все / Не сопоставленные / Сопоставленные / Привязаны к архивному товару», отдельный переключатель «Показывать архивные карточки». По умолчанию открывается фильтр «Не сопоставленные» — это рабочий список.
3. Кнопка «Сопоставить автоматически» открывает модалку с режимами (перебивать автоматические / ручные привязки, сбрасывать несовпавшие, пробный прогон) и по завершении показывает список изменённых привязок «было → стало» и итог.
4. Остаток разбирается вручную через `CatalogItemsSelect`. Источник привязки виден чипом «авто» / «вручную» — понятно, что проверял человек, а что машина.
5. Если нужной позиции в каталоге нет — переход в каталог, создание позиции, возврат к списку.

### Шаг 5 — Повседневная работа

- Quartz синхронизирует активные аккаунты по интервалу. Новые карточки приезжают несопоставленными.
- Число несопоставленных карточек видно в списке аккаунтов и на вкладке «Обзор»; бейдж в сайдбаре отложен (см. «Принятые решения»).
- Ручной запуск синхронизации доступен кнопкой в любой момент; повторный запуск при активном — `409`.
- Аккаунт можно деактивировать (`IsActive = false`) — фоновая синхронизация прекращается, все данные и привязки сохраняются. Удаление аккаунта каскадно удаляет склады и карточки и блокируется, если по нему импортированы заказы.

Шаги работы с заказами — в [marketplaces-orders-specification.md](marketplaces-orders-specification.md).

---

## Конфигурация и развёртывание

```
"Marketplaces": {
  "KeyRingPath": "/keys",
  "SyncScanCron": "0 * * * * ?",
  "SyncScanEnabled": true,
  "DefaultSyncIntervalMinutes": 30,
  "Ozon": {
    "BaseUrl": "https://api-seller.ozon.ru",
    "TimeoutSeconds": 60,
    "PageDelayMs": 200,
    "LabelBatchSize": 100,
    "LabelSplitThreshold": 10,
    "LabelPollAttempts": 6,
    "LabelPollDelayMs": 1500,
    "FboImportOverlapHours": 6,
    "FbsImportOverlapHours": 6,
    "FbsImportWindowPastDays": 60,
    "ReturnsImportOverlapHours": 6,
    "AccrualRequestDelayMs": 1000,
    "AccrualsImportWindowPastDays": 14,
    "AccrualsOverlapDays": 14,
    "AccrualsFullPassIntervalHours": 24,
    "BuyoutRequestDelayMs": 30000,
    "BuyoutAfterAccrualDelayMs": 60000,
    "BuyoutsPauseResetHour": 4,
    "BuyoutsMinPauseMinutes": 60
  },
  "Wildberries": {
    "TimeoutSeconds": 60,
    "PageDelayMs": 300,
    "RateLimitRetryAttempts": 5,
    "RateLimitRetryDelayMs": 2000,
    "ActiveTasksWindowDays": 30,
    "ReportRequestDelayMs": 61000,
    "ReportTimeoutSeconds": 300,
    "ReportPageSize": 5000,
    "ReturnsLookbackDays": 90,
    "FboStatusLookbackDays": 90,
    "AccrualsLookbackDays": 14,
    "LabelBatchSize": 100,
    "StickerScale": 0.92
  },
  "Labels": {
    "MaxArticlesOnLabel": 3,
    "FontResourceName": "ProjectWarehouse.Server.Resources.Fonts.LabelFont.ttf",
    "FontSize": 8,
    "Layouts": {
      "OzonScanitLabel": {
        "TextCorner": "BottomLeft",
        "MarginX": 10,
        "MarginY": 10,
        "TextArea": { "X": 8, "Y": 53, "Width": 152, "Height": 15 }
      },
      "OzonPostingLabel": { "TextCorner": "TopRight", "MarginX": 6, "MarginY": 6 },
      "WildberriesSticker": { "TextCorner": "LeftEdge", "MarginX": 4 }
    },
    "CacheTtlDays": 30,
    "GcCron": "0 15 3 * * ?",
    "MaxOrdersPerJob": 1000
  }
}
```

`CacheTtlDays` и `GcCron` настраивают сборщик кешированных этикеток — см. [marketplaces-orders-specification.md](marketplaces-orders-specification.md#срок-жизни-кеша-этикеток).

`MaxOrdersPerJob` — сколько заказов принимает один вызов `POST /api/orders/labels`; больше — `422 outOfRange` с `args.max`.

`YandexMarket` задаёт окна импорта и нахлёст, таймауты и паузы страниц/отчётов. Генерация отчёта разделяет
квоту бизнеса, её интервал не меньше двух минут. Клиент этикеток не следует перенаправлениям и передаёт ключ
только хосту API Яндекса; загрузчик финансового архива работает без ключа. `YandexMarket:LabelScale` (0,92)
задаёт долю страницы 58 × 40 мм для пропорционального вписывания ярлыка справа, по центру высоты.
`YandexMarketLabel` печатает артикулы и название магазина слева снизу вверх (`LeftEdge`, `MarginX = 4` pt), как WB.

`Layouts` задаёт место для артикулов отдельно для каждого формата этикетки — `OzonScanitLabel`, `OzonPostingLabel` и `WildberriesSticker`, см. [«Получение этикеток»](marketplaces-orders-specification.md#получение-этикеток). У старой этикетки с номером отправления содержимое повёрнуто, и её левый нижний угол занят номером. У стикера WB свободного угла нет: он уменьшен до `StickerScale` и прижат к правому краю, а артикул идёт в полосу слева от него. `TextCorner` — угол, в который наносятся артикулы: `TopLeft`, `TopRight`, `BottomLeft` (по умолчанию), `BottomRight`, либо `LeftEdge` — вдоль левого края, снизу вверх, по центру высоты; строки повёрнуты на четверть оборота против часовой и следующая ложится правее, `MarginY` не используется. `MarginX` и `MarginY` — отступы от вертикального и горизонтального края **выбранного угла**. Строки читаются сверху вниз независимо от угла: первый артикул — верхняя строка блока. Новый формат этикетки — это новое свойство в `LabelLayoutsOptions`, член `LabelKind` и ветка его опознания в `MarketplaceLabelService.Identify`.

`LabelPollAttempts` и `LabelPollDelayMs` задают опрос задания на формирование этикеток — см. [«Неготовность этикетки»](#неготовность-этикетки--не-ошибка).

`OzonScanitLabel.TextArea` задаёт прямоугольник для артикулов в PDF-пунктах. `X` и `Y` отсчитываются от левого верхнего угла страницы вправо и вниз. Кегль подбирается по ширине самой длинной строки и видимой высоте блока с учётом межстрочного расстояния. При расчёте высоты используются контуры букв TrueType, а для других шрифтов — высота строки. Если область отсутствует или не помещается на странице, действуют `TextCorner`, `MarginX`, `MarginY` и общий `FontSize`.

`LabelBatchSize` — сколько отправлений уходит в одно задание на этикетки. Потолок Ozon — 1000 (`maxItems` на `posting_numbers`); значение по умолчанию держится заметно ниже, потому что методы этикеток в бете, а задание готово не раньше самого медленного отправления в нём.

`LabelSplitThreshold` — граница перезапроса неудавшейся пачки: больше неё пачка делится пополам, не больше — перезапрашивается по одному. См. [«Получение этикеток»](marketplaces-orders-specification.md#получение-этикеток).

`FboImportOverlapHours` — единственный регулятор стоимости фонового импорта FBO, и она линейна по нему: см. [«Докуда дочитали»](marketplaces-orders-specification.md#докуда-дочитали).

`FbsImportOverlapHours` — то же для фонового импорта FBS мимо склада. `FbsImportWindowPastDays` — обязательный период по дате создания для этого импорта; должен пережить самую долгую доставку: см. [«Отправления FBS мимо склада»](marketplaces-orders-specification.md#отправления-fbs-мимо-склада).

`ReturnsImportOverlapHours` и `ReturnsImportWindowPastDays` (по умолчанию 6 часов и 14 дней) — то же для потока изменений возвратов: см. [«Поток изменений»](marketplaces-returns-specification.md#поток-изменений).

`AccrualRequestDelayMs` — пауза между запросами начислений: общая `PageDelayMs` для этого метода слишком коротка. `AccrualsImportWindowPastDays`, `AccrualsOverlapDays` и `AccrualsFullPassIntervalHours` задают окна чтения начислений: см. [«Синхронизация»](marketplaces-accruals-specification.md#синхронизация).

`BuyoutRequestDelayMs` — пауза между окнами отчёта о выкупах, `BuyoutAfterAccrualDelayMs` — перед его первым окном после запросов журнала. `BuyoutsPauseResetHour` и `BuyoutsMinPauseMinutes` задают паузу после его `429`: до ближайшего этого часа по Москве, но не короче минимума. См. [«Выкупленные площадкой товары»](marketplaces-accruals-specification.md#выкупленные-площадкой-товары).

`Wildberries` — настройки провайдера WB. `TimeoutSeconds`, `RateLimitRetryAttempts`, `RateLimitRetryDelayMs` — то же, что у Ozon, кроме финансового клиента (см. [«Клиент Wildberries»](#клиент-wildberries)); `PageDelayMs` — пауза между страницами. `ActiveTasksWindowDays` — сколько дней по дате создания перебирается в поиске заданий `new`/`confirm`: см. [«Wildberries»](marketplaces-orders-specification.md#wildberries). `ReportRequestDelayMs` — пауза между страницами отчёта о реализации (лимит WB — вызов в минуту), `ReportTimeoutSeconds` — потолок одной его страницы вместе с телом, `ReportPageSize` — строк на странице, `AccrualsLookbackDays` — насколько раньше конца периода он читается: см. [«Wildberries»](marketplaces-accruals-specification.md#wildberries). `ReturnsLookbackDays` — глубина отчёта о возвратах на каждом проходе: см. [«Wildberries»](marketplaces-returns-specification.md#wildberries). `FboStatusLookbackDays` — глубина статистики при догоне статусов FBW: см. [«Wildberries»](marketplaces-orders-specification.md#wildberries). `LabelBatchSize` — заданий в запросе стикеров, потолок WB — 100. `StickerScale` — доля страницы 58×40 мм, которую занимает стикер; полосы слева хватает на одну строку артикула.

В `docker-compose.yml` и `docker-compose.prod.yml` добавляется том для кольца ключей Data Protection:

```
volumes:
  - dataprotection-keys:/keys
```

Утрата тома делает сохранённые `Api-Key` нерасшифровываемыми — том обязателен к бэкапу наравне с БД.

---

## Отложено

- **Выгрузка остатков в маркетплейс** — `/v2/products/stocks`. Требует однозначной привязки склада: остаток по `CatalogItem` агрегируется в рамках `Warehouse`, привязанного к складу маркетплейса. Для виртуальных целей маппинга остаток вычисляется, а не читается напрямую: `Variation` → сумма остатков по членам вариации, `Bundle` → минимум по компонентам с учётом их количеств. Обход дерева здесь тот же, что уже делает `ICatalogService.ComputeContainsUnitAsync`.
- **Обновление цен** — `/v1/product/import/prices`.

---

## Принятые решения

Вопросы, разобранные при проектировании, и принятый по ним выбор — чтобы к ним не возвращались повторно.

| Вопрос | Решение | Следствие |
|--------|---------|-----------|
| Кратность привязки складов | **N:1** — несколько складов маркетплейса на один `Warehouse` | Оверселлинг при выгрузке остатков — известный принятый долг, разбирается на этапе выгрузки |
| Отдельное право на маппинг | **Да**, `integrations.map` отдельно от `integrations.edit` | Товаровед сопоставляет карточки и склады, к API-ключам доступа не имеет |
| Отдельное право на синхронизацию | **Да**, `integrations.sync` отдельно от `integrations.map` | Запуск импорта выдаётся оператору без права менять привязки; ролям, у которых был только `map`, синхронизацию выдают заново вручную |
| Хранение сырого ответа маркетплейса | **Нет**, `RawPayload` не заводится | Новое поле добавляется колонкой и заполняется следующей плановой синхронизацией |
| Карточка привязана к архивной позиции | Привязка **сохраняется**, показывается чипом «Привязана к архивному товару» | `[Projectable] IsMappedToArchivedItem` + значение фильтра `archivedItem` |
| Остаток карточки, привязанной к `Variation` | **Сумма** остатков по членам вариации | Завышает доступность, если ревизии не полностью взаимозаменяемы; принято осознанно |
| Отмена запущенной синхронизации | **Не нужна** в первой версии | Значение `MarketplaceSyncStatus.Canceled` остаётся зарезервированным и в UI не используется |
| Хранение ошибок запуска | **`AppFieldError` в jsonb**, а не строка | Фронт локализует по `code` + `args`; номера `ErrorCode` пиннятся и не перенумеровываются |
| Клиент Ozon | **Генерация NSwag**, библиотекой в процессе, без `.nswag`-конфига | Следующие методы бесплатны; ценой — санитайзер для Swagger-2.0-наследия в спеке Ozon |
| Живые счётчики синхронизации | **SSE**, опрос остался запасным механизмом | События `marketplaceSyncProgress` / `marketplaceSyncFinished`, см. [realtime-specification.md](realtime-specification.md) |
| Бейдж несопоставленных в сайдбаре | **Отложен** | Требует поля `badge` в общем `SectionConfig` и в типах `navItems.ts`, плюс отрисовки в `SidebarNavTree` ради одного раздела; `/accounts/unmapped-count` реализован, но не используется |
| Вкладки на странице аккаунта | **`<Tabs>` + `?tab=`**, а не отдельные маршруты | Аккаунт грузится один раз, фильтры вкладок живут в тех же query-параметрах |
| Цвета и размеры Ozon | **Модель не меняется**, `model_id` и атрибуты не сохраняются | Каждый вариант — отдельный товар со своим `offer_id`, он и так ложится на одну `MarketplaceCard` |

---

## Открытые вопросы

Синхронизация с боевым ключом Ozon (реальные склады и карточки, автосопоставление, архивация по `SyncedAt`) не проверялась — нужен настоящий аккаунт продавца.

