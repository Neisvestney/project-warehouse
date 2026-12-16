# Складские операции

[Предметные области](../README.md) · [Указатель по этапам](../../technical-specification.md) · [Интерфейс склада](../../frontend/warehouse.md)

| Задача | Правило | Код |
|---|---|---|
| Принять поставку или выпуск с производства | [Приёмка](receipts.md), [размещение выпуска](receipts.md#выпуск-производства) | [ReceiptsController](../../../src/ProjectWarehouse.Server/Controllers/ReceiptsController.cs) |
| Собрать и отгрузить заказ | [Заказы](../orders/README.md) | [OrdersController](../../../src/ProjectWarehouse.Server/Controllers/OrdersController.cs) |
| Перенести товар между ячейками | [Перемещения](transfers.md) | [TransfersController](../../../src/ProjectWarehouse.Server/Controllers/TransfersController.cs) |
| Указать причину и провести списание | [Списания](writeoffs.md) | [WriteoffsController](../../../src/ProjectWarehouse.Server/Controllers/WriteoffsController.cs) |
| Сверить фактическое наличие с учётом | [Инвентаризация](stocktakes.md), [правило «ячейка авторитетна»](stocktakes.md#правило-ячейка-авторитетна) | [StocktakesController](../../../src/ProjectWarehouse.Server/Controllers/StocktakesController.cs) |
| Изменить статус или тег нескольких документов | [Массовые действия](batch.md), [теги документов](../../items-specification.md#document-tags) | [Списки документов](../../../src/projectwarehouse.client/src/pages/OperationsPage/) |

Для проверки выпуска проследите путь от [подтверждения сборки](../printing/operations.md) до размещения в ячейке. При изменении массовых действий проверьте выборку из документов в разных статусах. [Тесты журнала изменений](../../../tests/ProjectWarehouse.Server.Tests/BatchChangelogTests.cs) проверяют запись и публикацию событий, а допустимые переходы описаны в правилах конкретной операции.
