# Заказы

[Указатель проекта](../../README.md) · [Содержание спецификации](../../orders-specification.md)

## Где искать правила

| Задача | Правила | Где проверить |
|---|---|---|
| Определить тип заказа и разобраться с коробками | [Модель заказа](model.md), [внешние заказы](model.md#внешние-заказы) | [Заказы](../../../src/ProjectWarehouse.Server/Models/Orders/), [склад внешних заказов](../../../src/ProjectWarehouse.Server/Services/ExternalOrderWarehouseService.cs) |
| Собрать комплект по частям или обработать ошибку массовой сборки | [Комплектация](fulfillment.md), [ошибки batch-fulfill](fulfillment.md#ошибки-в-ответе-batch-fulfill) | [Обработка заказов](../../../src/ProjectWarehouse.Server/Services/OrderService.cs) |
| Разделить работу между сборщиками и проверить движение товара | [Задания и статусы](tasks.md), [остатки](tasks.md#влияние-на-остатки) | [Обработка заказов](../../../src/ProjectWarehouse.Server/Services/OrderService.cs) |
| Найти заказ, назначить сотрудника или уточнить условия отгрузки | [Операции с заказами](operations.md), [права](../../permissions.md) | [Контракт сервиса](../../../src/ProjectWarehouse.Server/Services/IOrderService.cs) |
| Проверить состав и подобрать товар | [Проверка сборки](checks.md), [интерфейс сборщика](assembly.md) | [Проверка](../../../src/ProjectWarehouse.Server/Services/AssemblyCheckService.cs), [подсказки](../../../src/ProjectWarehouse.Server/Services/AssemblyPickHintService.cs) |
| Проследить историю экземпляра и проверить расчёты | [Финансы заказа](finance.md) | [Расчёт](../../../src/ProjectWarehouse.Server/Services/OrderFinanceService.cs), [тесты](../../../tests/ProjectWarehouse.Server.Tests/OrderFinanceServiceTests.cs) |

## Смежные правила

- [Заказы маркетплейсов](../../marketplaces-orders-specification.md) описывают черновики FBS, привязку и этикетки.
- [Каталог](../../items-specification.md#bundlevariation-nesting) определяет правила вложенности комплектов.
- [Прогноз остатков](../../stock-forecast-specification.md) описывает расчёт потребности в товаре.
