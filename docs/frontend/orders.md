# Список заказов и состав заказа

[Фронтенд](README.md)

## Orders

## `OrdersListPage` slots

The orders list is shared by every order type, so type-specific behaviour arrives as props rather than an
internal `type === "fbs"` branch: `headerActions?`, `bulkActions?: (selectedOrders: OrderSummaryDto[]) => BulkAction[]`,
`extraColumns?: {key, label, render, sortBy?, align?, noWrap?, defaultHidden?}[]` (`noWrap` keeps a column such as the posting number on one line, header included), `marketplaceFilters?`, `supplyFilter?`, `defaultIncludeExternal?`, `showExternalFilter?`,
`hiddenColumns?: OrderSortBy[]`, `alwaysShownStatusDates?: OrderStatus[]`, `statusDateLabels?` and `showNotes?`. That keeps marketplace synchronization actions —
and the `integrations.sync` permission — out of the pages that have nothing to do with marketplaces.

When a fetched page contains more than 50 orders, the table virtualizes rows against the window viewport.
It measures the table body's position and the height of each mounted row, and uses spacer rows to reserve
the remaining height in the document. Fixed column widths keep the header and cells aligned during scrolling.
Select-all, Shift+click and bulk actions use the entire fetched page, including rows outside the viewport.

`OrdersListPage` owns the sortable «Площадка» column. It renders the marketplace name as a small chip in its
brand color, or «—» for an order without a marketplace. The column is always visible for FBO postings;
other order lists offer it as an initially hidden column in the display settings.
FBO postings also show «Аккаунт продавца» by default, with sorting by account name; the display settings
allow hiding this column.

`bulkActions` receives **every** selected order, not just the subset a built-in action cares about. Built-in
status transitions come from `getOrderBulkTransitions(type)` in `orderBulkTransitions.tsx`: each entry names its
source statuses, target, label and whether it is a toolbar button (`primary`), goes into the «Ещё» menu, or asks
for confirmation first. A new bulk transition is one more entry there — the page filters the selection by `from`
and sends it through `batch-transition-status`. The page merges `bulkActions`, self-assign, the applicable
transitions and the «Теги» action (every selected order, under the same edit permission) into one `BulkAction[]`
in that order; the selection toolbar appears whenever something is selected
and that list is non-empty. The selection itself is
held by [`useSelectedItems`](../frontend-state.md#useselecteditemsgetid-freshitems) as full `OrderSummaryDto` rows, so it
survives paging and filter changes: the toolbar count, the per-action subsets and `bulkActions`
all read from the accumulated selection rather than from the visible page. The hook is handed the fetched page,
so a row selected long ago is re-checked against its current status instead of the snapshot taken when the
checkbox was ticked. The bar itself is [`BulkBar`](lists.md#bulkbar). Adding an
`extraColumns` entry also widens the loader/empty-row `colSpan`, which is computed rather than hard-coded —
as does dropping the notes column with `showNotes={false}` (the marketplace pages trade it for the posting number).

Columns with `defaultHidden` use [`TableColumnsButton` / `useTableColumns`](tables.md#tablecolumnsbutton--usetablecolumns)
in the summary bar's right-hand `infoActions` slot. The list uses the `columns` query param and
`orders.<type>.columns` storage key. Only visible
columns count towards the table's `colSpan`; display preferences are independent of filters and pagination.
An extra column's `sortBy: OrderSortBy` enables server sorting through its header. Only visible extra columns
are passed to `useTableSort`, so hiding the active sort column falls back to the default order.
The FBS list offers «Рекомендуемая отгрузка» and «Сборка начата» as initially hidden columns in the display
settings. They display the marketplace's recommended ship-by time and the WMS assembly start time in local
date and time. Sorting applies across all matching orders, with missing dates last in either direction and the
order id breaking ties.
The FBS list offers «Дата получения стикера», showing the latest label fetch across the order's parcels in
local date and time, or «—» when no fetch timestamp is available. Its header sorts by the same latest fetch
timestamp across all matching orders, with missing dates last in either direction and the order id breaking ties.
Label regeneration updates the timestamp;
label cache cleanup clears it. `DateTimeText` shares the date/time presentation with `DateTimeTableCell`.

Внешние заказы (`IsExternal`, см. [orders-specification.md](../domains/orders/model.md#внешние-заказы)) скрыты из
списка по умолчанию; их показ включают редко, поэтому тумблер — квадратный `ToggleButton` с одной иконкой `AltRoute` (заказ шёл в обход склада) и
подсказкой в слоте `actions` у `FiltersBar`, справа от фильтров. Он шлёт `includeExternal`, подсвечивается, пока
включён, и сделан 40×40 — ровно по высоте соседних `size="small"` полей. Раздел, где
внешними являются **все** заказы, поднимает тумблер пропсом `defaultIncludeExternal` — иначе он открывался бы
пустым. Само стартовое положение в URL не пишется: параметр `external` появляется только тогда, когда
пользователь отклонил его от умолчания раздела. Там, где выбор между внешними и складскими заказами
бессмысленен, тумблер убирается совсем — `showExternalFilter={false}`.

`hiddenColumns` перечисляет колонки из базового набора (`number`, `status`, `warehouseName`,
`plannedShipmentAt`, `createdAt`), которые разделу не нужны: колонка исчезает и из шапки, и из строк, вместе с
ней уходит парный фильтр («Склад» в панели для `warehouseName`, табы статусов для `status`) и его значение
перестаёт попадать в запрос. `colSpan` пересчитывается сам.

Статусный фильтр — это [`StatusTabs`](lists.md#statustabs) над панелью фильтров. Колонка «Статус» в таблице остаётся и
при выбранном табе.
Первый таб «Активные» выбран по умолчанию и передаёт в API массив `statuses`: `draft`, `confirmed`, `assembly`,
`assembled`. Его счётчик — сумма этих статусов из `meta.statusCounts`. В URL отсутствие `status` означает
«Активные», `status=all` — «Все», отдельный статус сохраняется своим именем. При скрытой колонке `status`
оба статусных ограничения отсутствуют в запросе.

В сводке над таблицей две просрочки по `plannedShipmentAt`: «Просрочена сборка» (`error.main`) — заказ ещё не
собран (черновик, подтверждён, на сборке), и «Просрочена отгрузка» (`warning.main`) — собран, но не отгружен.
Обе кликабельны и включают фильтр `overdue=assembly|shipment` в URL, повторный клик его снимает. Числа
учитывают выбранный таб, но не сам `overdue`, поэтому вторая просрочка не обнуляется, пока включена первая.
На вкладке «Черновик» списка FBS рядом стоит «С непривязанными товарами» (`warning.main`, `meta.unmappedOrderCount`) —
сколько черновиков не перейдёт в работу, пока их товары не привяжут к каталогу; при нуле счётчик скрыт. Сервер
считает его только для `type=fbs&status=draft`, в остальных списках отдаёт 0. Клик включает фильтр `unmapped=1` в
URL, повторный клик снимает. Фильтр уходит в запрос только на этой вкладке: на другом табе он не действует, а
вернувшись на «Черновик», пользователь видит его снова включённым. В отличие от просрочек, `unmapped` сужает и
счётчики табов.

Даты в таблице (`Плановая отгрузка`, `Создан` и статусная колонка) рисует `DateTimeTableCell`: дата первой
строкой, время под ней капшеном; вертикальные отступы ячейки поджаты, чтобы строка таблицы почти не подросла.

Статусный фильтр добавляет свою колонку с отметкой времени: `Собран` (`assembledAt`) при `status=assembled` и
`Отгружен` (`shippedAt`) при `status=shipped`. Колонка встаёт после «Создан», сортируется наравне с остальными
(`OrderSortBy.AssembledAt` / `OrderSortBy.ShippedAt`) и учитывается в вычисленном `colSpan`. Список колонок,
переданный в `useTableSort`, меняется вместе с фильтром, поэтому при уходе
со статуса сортировка по исчезнувшей дате откатывается к дефолтной (`number`, `desc`). Остальные статусы
колонку не получают — в модели заказа других отметок времени нет. Раздел, которому такая дата нужна всегда,
называет статусы в `alwaysShownStatusDates`: их колонки стоят независимо от фильтра и не дублируются, когда
фильтр указывает на тот же статус. Заголовок такой колонки переопределяется через
`statusDateLabels: Partial<Record<OrderStatus, string>>` — там, где отметка означает не то же, что в складском
заказе.

`marketplaceFilters` renders `MarketplaceOrderFilters` (marketplace / account / posting status) and is the only
thing that puts `marketplaceType`, `marketplaceAccountId` and `marketplaceStatus` into the query — Direct never
sends them. The three filters live in the URL as `marketplace`, `account` and `mpStatus`; `status` stays the WMS
status. Marketplace and account share one Select: each marketplace is a bold item followed by its accounts,
indented, and a pick sets one half and clears the other (`onSourceChange(type, accountId)`, batched by
`setParam` into one navigation). An account already implies its marketplace, so the two never travel together.
The closed Select shows «Ozon · <аккаунт>» for an account. Item values are the account id or `type:<marketplace>`.

The picker never falls back to «Все маркетплейсы» while it is uncertain: on a deep link that carries `account=`
before the account list arrives, the Select renders a temporary «Загрузка…» item for that id. Collapsing to the
empty value would show a filter the URL and the request do not agree with.

## `OrderCompositionPreview`

В FBS столбец «Состав» использует вариант `composition`: название единственной уникальной позиции каталога
или «Несколько», если позиций несколько. Повторения одной позиции в разных коробках считаются одной
позицией. Название приходит в ответе списка и показывается без всплывающей подсказки. Наведение на
«Несколько» открывает тот же поповер, что и в столбце «Штук».
Новые столбцы FBS скрыты по умолчанию, а существующие доступны для отключения с сохранением выбора.
Даты сборки и отгрузки также автоматически показываются на соответствующих статусных вкладках.

Колонка «Штук» в списке заказов — это не просто чип с числом, а точка входа в состав заказа.
`OrderCompositionPreview` рисует тот же чип (`order.componentCount`, прочерк при `boxCount === 0`) и по ховеру с
задержкой 250 мс открывает `Popover` с составом: коробки, позиции с количествами, в подвале — «N коробок · M шт».
Заголовки коробок появляются только когда коробок больше одной; имя коробки берётся у
`formatBoxLabel(box, boxes)`, которому отдаётся весь список коробок превью, включая пустые — иначе нумерация
поехала бы. Хвост за лимитом показан строкой «… ещё N позиций» по `hiddenPositionCount`.

Запрос (`GET /api/orders/{id}/composition-preview`, см.
[orders-specification.md](../domains/orders/checks.md#превью-состава)) включается только после первого наведения
(`enabled`) и живёт со `staleTime` в минуту, так что список заказов не платит за состав тех строк, к которым не
притронулись. Пока ответа нет, в поповере стоят три скелетона фиксированной высоты — паддинги не прыгают.

Две вещи, без которых это не работает внутри таблицы. Чип получает `position: relative; z-index: 1`: строка —
[`LinkTableRow`](tables.md#linktablerow), её сплошная ссылка-оверлей лежит ниже и иначе съедает ховер. А у `Popover`
корневой слот получает `pointerEvents: "none"`, бумага — `pointerEvents: "auto"`: невидимый бэкдроп модалки
перехватил бы ховер на остальной таблице. `disableScrollLock` — чтобы открытие поповера не дёргало вёрстку
страницы. Закрытие отложено на 150 мс, а бумага сама гасит таймер по `onMouseEnter`, так что курсор успевает
переехать с чипа в поповер.

## `OrderCompositionSummaryDialog`

Действие «Посчитать…» в `BulkBar` списка заказов (`useOrderCompositionSummaryAction`, всегда в «Ещё», на всех
страницах `OrdersListPage`) открывает модалку со сводкой состава выбранных заказов, включая скрытые фильтрами
(см. [orders-specification.md](../domains/orders/checks.md#сводка-состава)). Id заказов фиксируются в момент клика.

Таблица — позиция с артикулом, «Кол-во, шт.», «Заказов», в подвале итог по позициям и штукам. Сортировка по клику
на заголовок живёт в локальном стейте, а не в URL через `useTableSort`: параметры модалки столкнулись бы с
сортировкой самого списка. По умолчанию — по количеству по убыванию, при равенстве — по названию. «Копировать»
кладёт в буфер строки `Название (артикул) — N шт.` в текущем порядке и строку «Итого».

Название позиции — `CatalogItemLink`, открывающий `CatalogItemDrawer` из локального стейта
(`useDrawerLocalState` + `backClosable`), а не через search-param: модалка держится на `useBackClosable`, и
вложенный в неё оверлей хранит открытость у себя ([Overlays](../frontend-state.md#overlays)).

## `useAssemblyCheckAction`

Действие «Получится ли собрать?» в `BulkBar` списка заказов, на всех страницах `OrdersListPage`, рядом с
«Посчитать…». По клику id выбранных заказов уходят в `POST /api/orders/assembly-check/preview` (кнопка
показывает ожидание), ответ превращается в `SelectedTaskInfo[]`, и открывается
[`BatchAssemblyDialog`](assembly-page.md#ordersassemblypage--диалоги-фулфилмента) с `mode="check"` (см.
[orders-specification.md § Проверка сборки](../domains/orders/checks.md#проверка-сборки)). Заказ с `Unit`-заданием
выпадает целиком, задания без остатка пропускаются. Выпавшее перечисляет `notice` диалога: «Не проверяются: не
черновик, не подтверждён и не на сборке — N заказов; с единичными товарами — …; уже собраны полностью — …».
Хук отдаёт `{getAction, dialogs}`, `dialogs` рендерит вызывающий.
