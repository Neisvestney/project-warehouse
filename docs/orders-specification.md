# Спецификация системы заказов

[Карта заказов и ссылки на код](domains/orders/README.md)

## Обзор

[Типы заказов и структура коробок](domains/orders/model.md#обзор)

## Типы заказов

[Типы заказов и структура коробок](domains/orders/model.md#типы-заказов)

### FBS

[Типы заказов и структура коробок](domains/orders/model.md#fbs)

### Поставка FBO (`FboSupply`)

[Типы заказов и структура коробок](domains/orders/model.md#поставка-fbo-fbosupply)

### Отправление FBO (`FboPosting`)

[Типы заказов и структура коробок](domains/orders/model.md#отправление-fbo-fboposting)

### Прямой (Direct)

[Типы заказов и структура коробок](domains/orders/model.md#прямой-direct)

## Внешние заказы

[Типы заказов и структура коробок](domains/orders/model.md#внешние-заказы)

## Модель данных

[Типы заказов и структура коробок](domains/orders/model.md#модель-данных)

### Заказ (`Order`)

[Типы заказов и структура коробок](domains/orders/model.md#заказ-order)

### Коробка (`OrderBox`)

[Типы заказов и структура коробок](domains/orders/model.md#коробка-orderbox)

#### UI: одна коробка

[Типы заказов и структура коробок](domains/orders/model.md#ui-одна-коробка)

#### Управление коробками во время сборки

[Типы заказов и структура коробок](domains/orders/model.md#управление-коробками-во-время-сборки)

### Компонент коробки (`OrderBoxComponent`)

[Типы заказов и структура коробок](domains/orders/model.md#компонент-коробки-orderboxcomponent)

## Сборка Bundle в заказе

[Комплектация и массовая сборка](domains/orders/fulfillment.md#сборка-bundle-в-заказе)

### Разрешённая позиция (`ResolvedCatalogItemId`)

[Комплектация и массовая сборка](domains/orders/fulfillment.md#разрешённая-позиция-resolvedcatalogitemid)

### Полнота комплекта

[Комплектация и массовая сборка](domains/orders/fulfillment.md#полнота-комплекта)

### Сборка по частям

[Комплектация и массовая сборка](domains/orders/fulfillment.md#сборка-по-частям)

### Аудит фулфилмента

[Комплектация и массовая сборка](domains/orders/fulfillment.md#аудит-фулфилмента)

### Дефолтная ячейка склада в фулфилменте

[Комплектация и массовая сборка](domains/orders/fulfillment.md#дефолтная-ячейка-склада-в-фулфилменте)

### Сборка нескольких одинаковых Bundle за раз

[Комплектация и массовая сборка](domains/orders/fulfillment.md#сборка-нескольких-одинаковых-bundle-за-раз)

### Задание с `Unit` недоступно для массовой сборки

[Комплектация и массовая сборка](domains/orders/fulfillment.md#задание-с-unit-недоступно-для-массовой-сборки)

### Работа с остатком, а не с полным количеством

[Комплектация и массовая сборка](domains/orders/fulfillment.md#работа-с-остатком-а-не-с-полным-количеством)

### Ошибки в ответе `batch-fulfill`

[Комплектация и массовая сборка](domains/orders/fulfillment.md#ошибки-в-ответе-batch-fulfill)

### Защита от повторной отправки (`batch-fulfill`)

[Комплектация и массовая сборка](domains/orders/fulfillment.md#защита-от-повторной-отправки-batch-fulfill)

### Смена статуса задания в `batch-fulfill`

[Комплектация и массовая сборка](domains/orders/fulfillment.md#смена-статуса-задания-в-batch-fulfill)

## Задания на сборку (`AssemblyTask`)

[Задания, статусы и складские остатки](domains/orders/tasks.md#задания-на-сборку-assemblytask)

### Структура задания

[Задания, статусы и складские остатки](domains/orders/tasks.md#структура-задания)

### Управление заданиями

[Задания, статусы и складские остатки](domains/orders/tasks.md#управление-заданиями)

### Корректировка заданий во время сборки

[Задания, статусы и складские остатки](domains/orders/tasks.md#корректировка-заданий-во-время-сборки)

### Разделение заказа на задания

[Задания, статусы и складские остатки](domains/orders/tasks.md#разделение-заказа-на-задания)

## Статусная модель

[Задания, статусы и складские остатки](domains/orders/tasks.md#статусная-модель)

### Статусы заказа

[Задания, статусы и складские остатки](domains/orders/tasks.md#статусы-заказа)

### Статусы задания на сборку

[Задания, статусы и складские остатки](domains/orders/tasks.md#статусы-задания-на-сборку)

## Влияние на остатки

[Задания, статусы и складские остатки](domains/orders/tasks.md#влияние-на-остатки)

### Отмена Fulfillment

[Задания, статусы и складские остатки](domains/orders/tasks.md#отмена-fulfillment)

## Особенности по типам

[Поиск, отгрузка и назначение заказов](domains/orders/operations.md#особенности-по-типам)

### Фильтры списка

[Поиск, отгрузка и назначение заказов](domains/orders/operations.md#фильтры-списка)

### Расширенный поиск (`Order.MatchesExtendedSearch`)

[Поиск, отгрузка и назначение заказов](domains/orders/operations.md#расширенный-поиск-ordermatchesextendedsearch)

### FBS — специфика

[Поиск, отгрузка и назначение заказов](domains/orders/operations.md#fbs--специфика)

### Поставка FBO — специфика

[Поиск, отгрузка и назначение заказов](domains/orders/operations.md#поставка-fbo--специфика)

### Отправление FBO — специфика

[Поиск, отгрузка и назначение заказов](domains/orders/operations.md#отправление-fbo--специфика)

### Прямые — специфика

[Поиск, отгрузка и назначение заказов](domains/orders/operations.md#прямые--специфика)

## Ролевая модель

[Поиск, отгрузка и назначение заказов](domains/orders/operations.md#ролевая-модель)

### Самостоятельный захват заказа (`orders.self_assign`)

[Поиск, отгрузка и назначение заказов](domains/orders/operations.md#самостоятельный-захват-заказа-ordersself_assign)

#### Массовый захват (`POST /api/orders/batch-self-assign`)

[Поиск, отгрузка и назначение заказов](domains/orders/operations.md#массовый-захват-post-apiordersbatch-self-assign)

#### Назначение на сотрудника (`POST /api/orders/batch-assign`)

[Поиск, отгрузка и назначение заказов](domains/orders/operations.md#назначение-на-сотрудника-post-apiordersbatch-assign)

#### Массовая смена статуса (`POST /api/orders/batch-transition-status`)

[Поиск, отгрузка и назначение заказов](domains/orders/operations.md#массовая-смена-статуса-post-apiordersbatch-transition-status)

## Превью состава

[Состав заказа и контроль сборки](domains/orders/checks.md#превью-состава)

## Сводка состава

[Состав заказа и контроль сборки](domains/orders/checks.md#сводка-состава)

## Проверка сборки

[Состав заказа и контроль сборки](domains/orders/checks.md#проверка-сборки)

### Подсказки «как в прошлый раз»

[Состав заказа и контроль сборки](domains/orders/checks.md#подсказки-как-в-прошлый-раз)

## Финансы заказа и история экземпляра

[Финансовый учёт заказов](domains/orders/finance.md#финансы-заказа-и-история-экземпляра)

## UI: сборка заказов

[Интерфейс сборки и открытые вопросы](domains/orders/assembly.md#ui-сборка-заказов)

## Отложено

[Интерфейс сборки и открытые вопросы](domains/orders/assembly.md#отложено)

## Открытые вопросы

[Интерфейс сборки и открытые вопросы](domains/orders/assembly.md#открытые-вопросы)
