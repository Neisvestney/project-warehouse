# Генерация клиентов и аутентификация

[Карта маркетплейсов](README.md)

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

**Регистрация.** `Program.cs` регистрирует шесть клиентов (`Common`, `Content`, `Marketplace`, `SellerAnalytics`, `Finance`, `Statistics`) через `AddWildberriesClient` с тем же resilience-хендлером, что у Ozon: таймауты от `Marketplaces:Wildberries:TimeoutSeconds`, отдельный ретрай `429` по `RateLimitRetryAttempts` / `RateLimitRetryDelayMs`. Исключение — `WildberriesFinanceClient`: отчёт о реализации разрешает один вызов в минуту, поэтому хендлер его не ретраит вовсе, а таймаут попытки у него — `ReportTimeoutSeconds`; страницы отчёта повторяет сама обёртка, см. [«Wildberries»](../../marketplaces-accruals-specification.md#wildberries). `WildberriesStatisticsClient` тоже получает таймаут `ReportTimeoutSeconds` — его страница доходит до десятков мегабайт, — но `429` ретраит как остальные: лимит метода — вызов в минуту со всплеском до десяти. Все шесть клиентов просят ответ сжатым (`AutomaticDecompression`). Обёртка `WildberriesClient : IWildberriesClient` (`Integrations/Wildberries/`) — доменные операции поверх сгенерированных клиентов; `WildberriesMarketplaceProvider` заворачивает `WildberriesApiException` в `MarketplaceApiException`, а полное тело ответа пишет `WildberriesResponseLogging.LogFailedResponse`.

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

**Аутентификация.** Ключ идёт в заголовок `Api-Key`. В спеке он объявлен только как security scheme, не параметром операций; `YandexMarketAuthHandler` берёт его у `IYandexMarketCredentialsProvider`. `businessId` и `campaignId` остаются параметрами методов. Аккаунт WMS соответствует одной кампании YM, несколько кампаний одного бизнеса подключаются отдельными аккаунтами с общим ключом — см. [marketplaces-fulfillment-specification.md](../../marketplaces-fulfillment-specification.md#аккаунт-yandex-market).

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

По пути наружу каждый `catch (OzonApiException)` пишет полное необрезанное тело в лог через `ILogger.LogFailedResponse` (`Integrations/Ozon/OzonResponseLogging.cs`). Усечение до 2000 символов касается только копии, которая едет в `MarketplaceSyncRun.Error` и дальше в UI. Правило целиком — в [observability-specification.md](../../observability-specification.md#тела-ответов-маркетплейса).

### Новые пакеты

| Пакет | Куда | Назначение |
|-------|------|------------|
| `Microsoft.Extensions.Http.Resilience` | `ProjectWarehouse.Server.csproj` | Ретраи, таймауты, circuit breaker |
| `Quartz.Extensions.Hosting` | `ProjectWarehouse.Server.csproj` | Планировщик синхронизации |
| `NSwag.CodeGeneration.CSharp` | `Neisvestney.Marketplaces.Generator.csproj` | Генерация клиентов |
| `YamlDotNet` | `Neisvestney.Marketplaces.Generator.csproj` | Чтение YAML-спек (Wildberries, Yandex Market) |

Пакеты ядра в зависимости сервера и библиотек клиентов **не попадают**: на ядро ссылаются только скрипты генерации. Серверный проект собирается без них.

`IHttpClientFactory`, фоновых воркеров и Data Protection в проекте до этого не было — модуль вводит всё три.
