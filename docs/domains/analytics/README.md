# Аналитика

[Карта предметных областей](../README.md) · [Все разделы спецификации](../../analytics-specification.md)

| Что нужно выяснить | Правила | Код |
|---|---|---|
| Какие заказы попадают в отчёт и на какую дату | [Каналы и продажи](sources.md#каналы), [дата заказа](sources.md#дата-заказа), [режим денег](sources.md#режим-денег) | [AnalyticsQueries](../../../src/ProjectWarehouse.Server/Services/AnalyticsQueries.cs) |
| Как сравнить магазины и прямые заказы | [Сводка](channels.md), [причины потерь](channels.md#причины-отмен-и-возвратов) | [AnalyticsChannelsService](../../../src/ProjectWarehouse.Server/Services/AnalyticsChannelsService.cs) |
| По каким отправлениям площадка ещё не начислила выплату | [Корзины](payouts.md#корзины), [доля выплаты](payouts.md#доля-выплаты) | [AnalyticsPayoutsService](../../../src/ProjectWarehouse.Server/Services/AnalyticsPayoutsService.cs) |
| Какие товары дают основную выручку и насколько стабилен спрос | [ABC](classes.md#abc-анализ), [XYZ](classes.md#xyz-анализ), [классы по месяцам](classes.md#классы-по-месяцам) | [AnalyticsAbcService](../../../src/ProjectWarehouse.Server/Services/AnalyticsAbcService.cs) |
| Кто может менять параметры расчёта | [Настройки](implementation.md#настройки), [права](implementation.md#права), [API](implementation.md#api) | [AnalyticsController](../../../src/ProjectWarehouse.Server/Controllers/AnalyticsController.cs) |
| Где искать страницы отчётов | [Фронтенд](implementation.md#фронтенд) | [Компоненты аналитики](../../../src/projectwarehouse.client/src/components/analytics/) |

Для классификации по расходу склада см. [прогноз запасов](../../stock-forecast-specification.md#классы-abc--xyz). Границы текущих отчётов описаны в [отложенных задачах и открытых вопросах](questions.md).

## Проверки

- [Расчёты показателей](../../../tests/ProjectWarehouse.Server.Tests/AnalyticsCalculatorTests.cs)
- [Скидки при расчёте выплат](../../../tests/ProjectWarehouse.Server.Tests/AnalyticsPayoutDiscountTests.cs)
