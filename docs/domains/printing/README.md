# 3D-печать

[Указатель проекта](../../README.md) · [Содержание спецификации](../../print-planning-specification.md)

## Где искать действующие правила

| Задача | Раздел | Где проверить |
|---|---|---|
| Открыть модуль и определить рабочее окно | [График](setup.md#2-рабочий-график-склада), [переключатель](setup.md#3-переключатель-модуля) | [Структура кода](setup.md#10-структура-кода), [Настройки](../../../src/ProjectWarehouse.Server/Features/PrintPlanning/PrintPlanningOptions.cs) |
| Настроить оборудование | [Принтеры](printers.md#4-принтеры-и-склад), [связь](printers.md#9-связь-с-принтерами), [шлюз](../../warehouse-gateway-specification.md) | [Интеграции](../../../src/ProjectWarehouse.Server/Features/PrintPlanning/Integrations/) |
| Проверить, какие детали даёт файл | [Библиотека G-code](production.md#5-библиотека-g-code-и-состав-выпуска) | [Нарезки и версии](../../../src/ProjectWarehouse.Server/Features/PrintPlanning/Domain/PrintPlate.cs) |
| Разобраться в долях и остатках | [Потребности и пропорции](production.md#6-потребности-и-пропорции-выпуска) | [Выбор комплектов](../../../src/ProjectWarehouse.Server/Features/PrintPlanning/Services/PrintShiftPlanner.cs), [учёт деталей](../../../src/ProjectWarehouse.Server/Features/PrintPlanning/Services/PrintOutputService.cs) |
| Проверить расписание | [Таймлайн и автопланирование](schedule.md#7-таймлайн-и-автопланирование) | [Календарь](../../../src/ProjectWarehouse.Server/Features/PrintPlanning/Services/PrintSchedulePlanner.cs), [тесты](../../../tests/ProjectWarehouse.Server.Tests/Features/PrintPlanning/PrintScheduleTests.cs) |
| Провести обход и принять товар | [Оператор](operations.md#8-задачи-оператора-и-следующий-обход), [приёмка](operations.md#1-приёмка-без-планового-количества) | [Страницы модуля](../../../src/projectwarehouse.client/src/pages/PrintPlanningPage/) |

## Термины

| Термин | Код | Значение |
|---|---|---|
| Нарезка | `PrintPlate` | Запись библиотеки, объединяющая версии |
| Версия нарезки | `PrintPlateVersion` | Конкретный G-code с длительностью и составом выпуска |
| Прогон | `PrintRun` | Одно задание на печать |
| Деталь | `PrintPart` | Компонент, который входит в состав товара |
| Остаток деталей | `PrintPartStock` | Количество годных деталей на складе |

## Проектирование

[План работ](../../plans/print-production/README.md) · [Симуляция 30 смен](../../research/printing/month.md) · [Предложение по алгоритму](../../architecture/decisions/0001-print-scheduling.md)
