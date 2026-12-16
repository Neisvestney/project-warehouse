# Контракт провайдера и получение этикеток

[Карта маркетплейсов](README.md)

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

Ozon объявляет все флаги, кроме `StockPush`; Wildberries — `Warehouses`, `Cards`, `SellerInfo`, `Orders`, `Labels`, `Returns`, `Accruals`, `Supplies`, `ReversedSaleReturns`, `Fbo`. `Fbo` — у площадки есть отправления со своего склада: импорт FBO и догон их статусов (фоновый и в импорте истории) идут только у провайдера с этим флагом. `ReversedSaleReturns` — выкупленный и возвращённый товар площадка показывает отменённым отправлением, и отличает его от отказа только сторно продажи в журнале (см. [«Выкуп и возврат по сторно»](../../marketplaces-accruals-specification.md#выкуп-и-возврат-по-сторно)).

**`ExternalPostingItem` не несёт ссылки на карточку** — в отправлении нет `product_id` (см. раздел исходных данных). Разрешение позиции в `MarketplaceCard` по `Sku`, затем по `OfferId`, делает сервис синхронизации.

**`Parcels = null` — «площадка мест не сообщает»**, и сервис заводит одно место без содержимого. Так отвечает Ozon. Пустой список не допускается: отправления без мест не бывает. Содержимое места ссылается на позицию по индексу в `Items`, а не по `Sku`: место содержит строку отправления, а не товар, и ссылка по индексу не зависит от того, как площадка идентифицирует товар.

#### Неготовность этикетки — не ошибка

`ExternalLabelDocument.IsReady = false` — это **не ошибка**, а штатный ответ «площадка ещё не сформировала этикетку». Провайдер возвращает его вместо `MarketplaceApiException` в трёх случаях: `create` не завёл ни одного задания; задание так и не дошло до `completed` за отведённые опросы; площадка отклонила запрос текстом, который распознан как неготовность. Иначе временная неготовность выглядела бы как отказ интеграции.

**`IsReady = false` — приговор всей пачке, `Unprinted` — отдельным отправлениям.** Первое означает «детализации нет»: какое из отправлений тормозит, из ответа не видно. Второе приходит вместе с `IsReady = true` и готовыми страницами остальных — площадка сама назвала тех, кого не напечатала, и перезапрашивать из-за них всю пачку незачем.

Распознавание живёт в одном общем хелпере (`OzonLabelHeuristics`), потому что Ozon сообщает о неготовности **двумя способами**: и как статус задания, и как отказ 400/409 с текстом — `The next postings aren't ready`, `NO_POSTINGS_FOR_BATCH_DOWNLOAD`.

Опрос задания короткий: `LabelPollAttempts` (6) попыток через `LabelPollDelayMs` (1500 мс). Ozon рекомендует запрашивать этикетку через 45–60 секунд после сборки отправления, но задание по уже собранному отправлению доходит до `completed` за пару секунд, поэтому запрос не держится открытым — не успело, значит вызывающая сторона повторит.

Формат ответа у площадок разный. Ozon отдаёт PDF на всю пачку — он едет в `Content` с `ContentType`, и страницы отправлениям сопоставляет сервис. Wildberries отдаёт по стикеру на задание, PNG 58×40 в base64. Провайдер сам заворачивает каждый в одностраничный PDF (`LabelPdfComposer.FromImage`) и кладёт в `Pages` с номером задания и `LabelKind.WildberriesSticker`. Такая страница уже привязана к отправлению, по тексту ничего не сопоставляется, а задание без страницы — то, которое площадка не напечатала. Стикер, который не раскодировался или не собрался в PDF, провайдер называет в `Unreadable` вместе с причиной, и сервис помечает такое задание `MarketplaceLabelFormatChanged` с этой причиной, остальные страницы пачки сохраняются.

**PDF пачки отдаётся целиком, а не по отправлению.** Первоначально контракт задумывался как `IReadOnlyList<ExternalLabel>` — по записи на отправление, — но это заставило бы провайдера резать PDF, то есть тащить туда PDFsharp, хотя та же спецификация помещает нарезку и пачки в сервис. Провайдер отвечает ровно за то, что вернула площадка; страницы отправлениям сопоставляет сервис — см. [«Получение этикеток»](../../marketplaces-orders-specification.md#получение-этикеток).

Все поля `ExternalSellerInfo` необязательные: площадка может отдавать лишь часть реквизитов, а у самозанятого нет ОГРН. `FetchSellerInfoAsync` вызывается только у провайдеров, объявивших флаг `SellerInfo`.

`IMarketplaceProviderRegistry.Get(MarketplaceType)` резолвит провайдера. `Capabilities` управляет UI: аккаунт без флага `Orders` не предлагается в модалке синхронизации заказов, без флага `Labels` — не даёт скачивать этикетки.

Различия площадок закрываются на уровне провайдера, а не схемы:

- **Форма учётных данных.** Ozon требует `ClientId` + `ApiKey`, Wildberries — только токен. Провайдер объявляет `RequiresClientId`; валидация запроса опирается на это, поле `ExternalClientId` в БД остаётся `null` для WB.
- **Пагинация.** Обе стратегии Ozon (`cursor`, `last_id`) и любая другая скрыты за `IAsyncEnumerable`.
- **Идентификаторы.** `ExternalId` — всегда `string`, хотя Ozon отдаёт `int64`. Это исключает миграцию, когда следующая площадка использует GUID или строковый nmID.

Возврат `IAsyncEnumerable` пакетами (а не одного списка) обязателен: у продавца могут быть десятки тысяч карточек, и держать их все в памяти не нужно — сервис синхронизации обрабатывает и сохраняет постранично.
