# Карта предметных областей

[Документация проекта](../README.md) · [Рецепты разработки](../README.md#recipes)

Выберите операцию, затем откройте бизнес-правила и соответствующий участок кода. Для проверки изменений на стыке областей просмотрите обе строки.

| Операция | Правила | Точка входа в код |
|---|---|---|
| Настроить организацию и доступ | [Организации](../organizations-specification.md), [права](../permissions.md) | [Настройки](../../src/projectwarehouse.client/src/pages/OrganizationsPage/) |
| Описать товар | [Каталог](../items-specification.md), [вложения](../data-files-specification.md) | [Карточки товаров](../../src/projectwarehouse.client/src/pages/CatalogPage/), [API](../../src/ProjectWarehouse.Server/Controllers/InventoryItemsController.cs) |
| Принять, переместить или пересчитать остатки | [Операции склада](warehouse/README.md) | [Операции](../../src/projectwarehouse.client/src/pages/OperationsPage/), [инвентаризация](../../src/ProjectWarehouse.Server/Controllers/StocktakesController.cs) |
| Спланировать выпуск деталей и собрать товар | [Карта 3D-печати](printing/README.md) | [Сервер](../../src/ProjectWarehouse.Server/Features/PrintPlanning/), [клиент](../../src/projectwarehouse.client/src/pages/PrintPlanningPage/) |
| Обработать и собрать заказ | [Заказы](orders/README.md), [рабочий день сборщика](../assembler-daily-routine.md) | [Заказы](../../src/ProjectWarehouse.Server/Controllers/OrdersController.cs) |
| Подключить площадку и синхронизировать данные | [Маркетплейсы](marketplaces/README.md), [проверка интеграций](../marketplaces-live-verification.md) | [Клиенты площадок](../../src/Marketplaces/), [интерфейс](../../src/projectwarehouse.client/src/pages/MarketplacesPage/) |
| Проследить заказ площадки до возврата | [Загрузка заказов](../marketplaces-orders-specification.md), [исполнение](../marketplaces-fulfillment-specification.md), [возвраты](../marketplaces-returns-specification.md) | [API площадок](../../src/ProjectWarehouse.Server/Controllers/MarketplacesController.cs) |
| Сверить начисления | [Начисления площадок](../marketplaces-accruals-specification.md) | [Финансы заказа](../../src/ProjectWarehouse.Server/Controllers/OrderFinanceController.cs) |
| Оценить продажи и запас | [Аналитика](analytics/README.md), [прогноз остатков](../stock-forecast-specification.md) | [Отчёты](../../src/projectwarehouse.client/src/pages/AnalyticsPage/), [прогноз](../../src/ProjectWarehouse.Server/Controllers/StockForecastController.cs) |
