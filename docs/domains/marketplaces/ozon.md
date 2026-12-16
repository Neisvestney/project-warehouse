# Методы Ozon Seller API

[Карта маркетплейсов](README.md)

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
| `POST /v1/finance/accrual/by-day` | `GetFinanceAccrualByDay` | [Начисления](../../marketplaces-accruals-specification.md) за один день | Beta; пагинация по `last_id`, курсор живёт 15 минут; `429` около одного запроса в секунду |
| `POST /v1/finance/products/buyout` | `GetFinanceProductsBuyout` | [Выкупленные Ozon товары](../../marketplaces-accruals-specification.md#выкупленные-площадкой-товары) за период | Период не длиннее 31 дня, без пагинации; нет даты и валюты строки; квота куда строже журнальной, `429` не ретраится |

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

Ответ `/v4/posting/fbs/list` **не является надмножеством** ответа `/v3/posting/fbs/get`. Только в карточке отдельного отправления есть `additional_data`, `courier`, `delivery_price`, `fact_delivery_date`, `previous_substatus`, `provider_status`, `product_exemplars`, `related_postings`, `related_weight_postings`; только в списке — `delivery_schema`, `destination_place_id`, `destination_place_name`, `is_click_and_collect`, `is_presortable`, `quantum_id`, `volume_weight`. Статус, подстатус и трек-номер есть в обоих, поэтому [догон статусов](../../marketplaces-orders-specification.md#догон-статусов) обходится списком.

### Формирование этикеток

Этикетка выдаётся двумя вызовами. `/v3/posting/fbs/package-label/create` принимает `posting_numbers` и отвечает списком `tasks[]`, каждый элемент — `task_id` и `task_type` (`big_label` или `small_label`). `/v2/posting/fbs/package-label/get` принимает один `task_id` и отвечает `status.code` (`pending`, `in_progress`, `completed`, `error`), счётчиками `postings_count` / `printed_postings_count`, списком `unprinted_postings[]` с причиной по каждому непропечатанному отправлению и — по готовности — ссылкой `file_url`.

`create` **идемпотентен**: повторный вызов с тем же набором номеров возвращает тот же `task_id`, поэтому неоконченное задание нигде не хранится — следующий запрос подберёт его сам.

`file_url` ведёт на публичный CDN (`ir.ozone.ru`) и скачивается **без** `Client-Id`/`Api-Key`; отдельный HTTP-клиент `ozon-label-download` намеренно не несёт учётных данных. Путь временный, поэтому файл забирается сразу. `Content-Type` приходит `application/octet-stream` и не используется — тип проставляется своим, а сигнатура `%PDF` проверяется по байтам.

> **Найдено при реализации: задание отвечает `NO_POSTINGS_FOR_BATCH_DOWNLOAD`.** Так `create` отклоняет отправление, для которого этикетка не печатается. Это штатная неготовность, а не отказ интеграции, поэтому маркер лежит в общем хелпере распознавания вместе с текстовыми — см. [«Неготовность этикетки»](providers.md#неготовность-этикетки--не-ошибка).

> **Найдено при реализации: на этикетке напечатан `scanit` или номер отправления** — смотря по формату, см. [«Получение этикеток»](../../marketplaces-orders-specification.md#получение-этикеток). Шрифт в PDF — сабсет с CID-кодировкой, поэтому штрихкод не виден ни в сыром файле, ни в распакованном контент-стриме: коды глифов приходится отображать обратно через `ToUnicode`-таблицу шрифта. Реализация — `Infrastructure/Labels/LabelTextReader.cs`; на этом стоит [сопоставление страниц отправлениям](../../marketplaces-orders-specification.md#получение-этикеток).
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

`POST /v4/posting/fbs/list` в whitelist входит, но **рабочий импорт FBS идёт не через него**: его фильтр требует `since` и `to`, то есть заставляет держать окно по датам и рисковать пропущенными заказами на его границе. Обнаружение работает через `/v4/posting/fbs/unfulfilled/list`, где обязательного окна нет (см. [«Обнаружение отправлений FBS»](../../marketplaces-orders-specification.md#обнаружение-отправлений-fbs)), а `/v4/posting/fbs/list` обслуживает [догон статусов](../../marketplaces-orders-specification.md#догон-статусов) и импорт истории: там период задан явно, и граница окна ничего не решает.

`POST /v3/posting/fbo/list` — единственный источник отправлений FBO: и обнаружение, и догон статусов идут через него, во втором случае по `filter.posting_numbers`. Оба фильтра требуют `since`/`to` и ограничены годом, поэтому запрос за более длинный период режется на окна шириной `OzonOptions.PostingPeriodWindowDays`.

`POST /v1/returns/list` — источник [возвратов](../../marketplaces-returns-specification.md). Годового предела у его периодов нет: импорт истории за несколько лет уходит одним запросом с курсором.
