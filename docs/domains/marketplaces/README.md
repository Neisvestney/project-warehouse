# Маркетплейсы

[Карта предметных областей](../README.md) · [Указатель проекта](../../README.md)

## Разделы спецификации

- [Методы Ozon Seller API](ozon.md)
- [Генерация клиентов и аутентификация](clients.md)
- [Учётные данные и модель данных](model.md)
- [Контракт провайдера и получение этикеток](providers.md)
- [Синхронизация и сопоставление карточек](sync.md)
- [API, права и журнал изменений](api.md)
- [Работа с магазином в интерфейсе](workflow.md)
- [Настройка и развёртывание](configuration.md)
- [Решения и открытые вопросы](decisions.md)

## Смежные процессы

- [Синхронизация заказов и этикетки](../../marketplaces-orders-specification.md), [сборка и грузоместа](../../marketplaces-fulfillment-specification.md).
- [Возвраты](../../marketplaces-returns-specification.md) и [начисления](../../marketplaces-accruals-specification.md).
- [Организации продавцов](../../organizations-specification.md) и [сверка с кабинетом площадки](../../marketplaces-live-verification.md).

## Код и тесты

| Задача | Где искать |
|---|---|
| Проверить возможности площадки | [Контракт провайдера](../../../src/ProjectWarehouse.Server/Integrations/Abstractions/IMarketplaceProvider.cs), [реализации](../../../src/ProjectWarehouse.Server/Integrations/), [клиенты API](../../../src/Marketplaces/) |
| Проследить запуск синхронизации | [Сервис](../../../src/ProjectWarehouse.Server/Services/MarketplaceSyncService.cs), [очередь и обработчик](../../../src/ProjectWarehouse.Server/Integrations/Sync/) |
| Проверить граничные случаи | [Очистка этикеток](../../../tests/ProjectWarehouse.Server.Tests/MarketplaceLabelsGcTests.cs), [миграция отмен](../../../tests/ProjectWarehouse.Server.Tests/MarketplaceCancellationMigrationTests.cs) |

## Обзор

Модуль интеграций подключает к WMS внешние торговые площадки. Подключены **Ozon Seller API**, **Wildberries** и **Яндекс Маркет**; площадки различаются провайдером, схема БД у них общая. Яндекс Маркет поддерживает кампании FBS и FBY, карточки, заказы, возвраты и начисления; склады продавца, грузоместа и этикетки относятся к FBS. Продажи FBY импортируются внешними отправлениями FBO. Поставки на склады Маркета, остатки FBY, DBS, запись статусов, маркировок и остатков в Яндекс Маркет не поддерживаются.

Первая версия покрывает четыре задачи:

1. Подключение магазина — хранение учётных данных (`Client-Id` + `Api-Key` у Ozon, токен у Wildberries) в зашифрованном виде.
2. Синхронизация складов маркетплейса и их привязка к `Warehouse` проекта.
3. Синхронизация карточек товаров маркетплейса и их привязка к `CatalogItem`.
4. Наблюдаемость — история запусков синхронизации, статусы, ошибки.

Вторая версия добавляет пятую задачу:

5. **Синхронизация заказов** — импорт отправлений маркетплейса (FBS и FBO) в заказы WMS, отслеживание их статуса на площадке, разовый импорт истории и печать этикеток с артикулами WMS. Отдельный документ: [marketplaces-orders-specification.md](../../marketplaces-orders-specification.md).

Отправления FBO синхронизируются как внешние продажи; обратная выгрузка остатков в маркетплейс отложена — см. раздел «Отложено».

> **Связь с доменом заказов:** номер отправления живёт в выделенной сущности `MarketplaceOrder` (1:1 с `Order`), а `OrderMarketplaceItem.MarketplaceCardId` — настоящий FK на `MarketplaceCard`. Обоснование — в разделе [«Заказ маркетплейса»](model.md#заказ-маркетплейса-marketplaceorder).
