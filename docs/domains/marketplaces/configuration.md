# Настройка и развёртывание

[Карта маркетплейсов](README.md)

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

`CacheTtlDays` и `GcCron` настраивают сборщик кешированных этикеток — см. [marketplaces-orders-specification.md](../../marketplaces-orders-specification.md#срок-жизни-кеша-этикеток).

`MaxOrdersPerJob` — сколько заказов принимает один вызов `POST /api/orders/labels`; больше — `422 outOfRange` с `args.max`.

`YandexMarket` задаёт окна импорта и нахлёст, таймауты и паузы страниц/отчётов. Генерация отчёта разделяет
квоту бизнеса, её интервал не меньше двух минут. Клиент этикеток не следует перенаправлениям и передаёт ключ
только хосту API Яндекса; загрузчик финансового архива работает без ключа. `YandexMarket:LabelScale` (0,92)
задаёт долю страницы 58 × 40 мм для пропорционального вписывания ярлыка справа, по центру высоты.
`YandexMarketLabel` печатает артикулы и название магазина слева снизу вверх (`LeftEdge`, `MarginX = 4` pt), как WB.

`Layouts` задаёт место для артикулов отдельно для каждого формата этикетки — `OzonScanitLabel`, `OzonPostingLabel` и `WildberriesSticker`, см. [«Получение этикеток»](../../marketplaces-orders-specification.md#получение-этикеток). У старой этикетки с номером отправления содержимое повёрнуто, и её левый нижний угол занят номером. У стикера WB свободного угла нет: он уменьшен до `StickerScale` и прижат к правому краю, а артикул идёт в полосу слева от него. `TextCorner` — угол, в который наносятся артикулы: `TopLeft`, `TopRight`, `BottomLeft` (по умолчанию), `BottomRight`, либо `LeftEdge` — вдоль левого края, снизу вверх, по центру высоты; строки повёрнуты на четверть оборота против часовой и следующая ложится правее, `MarginY` не используется. `MarginX` и `MarginY` — отступы от вертикального и горизонтального края **выбранного угла**. Строки читаются сверху вниз независимо от угла: первый артикул — верхняя строка блока. Новый формат этикетки — это новое свойство в `LabelLayoutsOptions`, член `LabelKind` и ветка его опознания в `MarketplaceLabelService.Identify`.

`LabelPollAttempts` и `LabelPollDelayMs` задают опрос задания на формирование этикеток — см. [«Неготовность этикетки»](providers.md#неготовность-этикетки--не-ошибка).

`OzonScanitLabel.TextArea` задаёт прямоугольник для артикулов в PDF-пунктах. `X` и `Y` отсчитываются от левого верхнего угла страницы вправо и вниз. Кегль подбирается по ширине самой длинной строки и видимой высоте блока с учётом межстрочного расстояния. При расчёте высоты используются контуры букв TrueType, а для других шрифтов — высота строки. Если область отсутствует или не помещается на странице, действуют `TextCorner`, `MarginX`, `MarginY` и общий `FontSize`.

`LabelBatchSize` — сколько отправлений уходит в одно задание на этикетки. Потолок Ozon — 1000 (`maxItems` на `posting_numbers`); значение по умолчанию держится заметно ниже, потому что методы этикеток в бете, а задание готово не раньше самого медленного отправления в нём.

`LabelSplitThreshold` — граница перезапроса неудавшейся пачки: больше неё пачка делится пополам, не больше — перезапрашивается по одному. См. [«Получение этикеток»](../../marketplaces-orders-specification.md#получение-этикеток).

`FboImportOverlapHours` — единственный регулятор стоимости фонового импорта FBO, и она линейна по нему: см. [«Докуда дочитали»](../../marketplaces-orders-specification.md#докуда-дочитали).

`FbsImportOverlapHours` — то же для фонового импорта FBS мимо склада. `FbsImportWindowPastDays` — обязательный период по дате создания для этого импорта; должен пережить самую долгую доставку: см. [«Отправления FBS мимо склада»](../../marketplaces-orders-specification.md#отправления-fbs-мимо-склада).

`ReturnsImportOverlapHours` и `ReturnsImportWindowPastDays` (по умолчанию 6 часов и 14 дней) — то же для потока изменений возвратов: см. [«Поток изменений»](../../marketplaces-returns-specification.md#поток-изменений).

`AccrualRequestDelayMs` — пауза между запросами начислений: общая `PageDelayMs` для этого метода слишком коротка. `AccrualsImportWindowPastDays`, `AccrualsOverlapDays` и `AccrualsFullPassIntervalHours` задают окна чтения начислений: см. [«Синхронизация»](../../marketplaces-accruals-specification.md#синхронизация).

`BuyoutRequestDelayMs` — пауза между окнами отчёта о выкупах, `BuyoutAfterAccrualDelayMs` — перед его первым окном после запросов журнала. `BuyoutsPauseResetHour` и `BuyoutsMinPauseMinutes` задают паузу после его `429`: до ближайшего этого часа по Москве, но не короче минимума. См. [«Выкупленные площадкой товары»](../../marketplaces-accruals-specification.md#выкупленные-площадкой-товары).

`Wildberries` — настройки провайдера WB. `TimeoutSeconds`, `RateLimitRetryAttempts`, `RateLimitRetryDelayMs` — то же, что у Ozon, кроме финансового клиента (см. [«Клиент Wildberries»](clients.md#клиент-wildberries)); `PageDelayMs` — пауза между страницами. `ActiveTasksWindowDays` — сколько дней по дате создания перебирается в поиске заданий `new`/`confirm`: см. [«Wildberries»](../../marketplaces-orders-specification.md#wildberries). `ReportRequestDelayMs` — пауза между страницами отчёта о реализации (лимит WB — вызов в минуту), `ReportTimeoutSeconds` — потолок одной его страницы вместе с телом, `ReportPageSize` — строк на странице, `AccrualsLookbackDays` — насколько раньше конца периода он читается: см. [«Wildberries»](../../marketplaces-accruals-specification.md#wildberries). `ReturnsLookbackDays` — глубина отчёта о возвратах на каждом проходе: см. [«Wildberries»](../../marketplaces-returns-specification.md#wildberries). `FboStatusLookbackDays` — глубина статистики при догоне статусов FBW: см. [«Wildberries»](../../marketplaces-orders-specification.md#wildberries). `LabelBatchSize` — заданий в запросе стикеров, потолок WB — 100. `StickerScale` — доля страницы 58×40 мм, которую занимает стикер; полосы слева хватает на одну строку артикула.

В `docker-compose.yml` и `docker-compose.prod.yml` добавляется том для кольца ключей Data Protection:

```
volumes:
  - dataprotection-keys:/keys
```

Утрата тома делает сохранённые `Api-Key` нерасшифровываемыми — том обязателен к бэкапу наравне с БД.
