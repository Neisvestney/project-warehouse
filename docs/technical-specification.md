# Техническое задание — Флоу WMS

Описание основных операционных флоу системы управления складом.

[Карта складских операций](domains/warehouse/README.md)

## Флоу 1: Приёмка товара

[Приёмка товара](domains/warehouse/receipts.md#флоу-1-приёмка-товара)

### Описание

[Приёмка товара](domains/warehouse/receipts.md#описание)

### Статусная модель

[Приёмка товара](domains/warehouse/receipts.md#статусная-модель)

### Участники

[Приёмка товара](domains/warehouse/receipts.md#участники)

### Пошаговый флоу

[Приёмка товара](domains/warehouse/receipts.md#пошаговый-флоу)

#### Фаза 1 — Администратор создаёт приёмку

[Приёмка товара](domains/warehouse/receipts.md#фаза-1--администратор-создаёт-приёмку)

#### Фаза 2 — Перевод в Planned

[Приёмка товара](domains/warehouse/receipts.md#фаза-2--перевод-в-planned)

#### Фаза 3 — Начало приёмки (Processing)

[Приёмка товара](domains/warehouse/receipts.md#фаза-3--начало-приёмки-processing)

#### Выпуск производства

[Приёмка товара](domains/warehouse/receipts.md#выпуск-производства)

#### Авто приёмка

[Приёмка товара](domains/warehouse/receipts.md#авто-приёмка)

#### Фаза 4 — Завершение (Finished)

[Приёмка товара](domains/warehouse/receipts.md#фаза-4--завершение-finished)

### Типы размещений (placements)

[Приёмка товара](domains/warehouse/receipts.md#типы-размещений-placements)

## Флоу 2: Отгрузка заказа

См. [orders-specification.md](domains/orders/README.md).

## Флоу 3: Перемещения

[Перемещения](domains/warehouse/transfers.md#флоу-3-перемещения)

### Модель операции

[Перемещения](domains/warehouse/transfers.md#модель-операции)

### Ошибки

[Перемещения](domains/warehouse/transfers.md#ошибки)

## Флоу 4: Списания

[Списания](domains/warehouse/writeoffs.md#флоу-4-списания)

### Описание

[Списания](domains/warehouse/writeoffs.md#описание)

### Статусная модель

[Списания](domains/warehouse/writeoffs.md#статусная-модель)

### Ключевые отличия от Приёмки

[Списания](domains/warehouse/writeoffs.md#ключевые-отличия-от-приёмки)

### Причины списания

[Списания](domains/warehouse/writeoffs.md#причины-списания)

### Пошаговый флоу

[Списания](domains/warehouse/writeoffs.md#пошаговый-флоу)

#### Шаг 1 — Создание черновика

[Списания](domains/warehouse/writeoffs.md#шаг-1--создание-черновика)

#### Шаг 2 — Формирование списка позиций

[Списания](domains/warehouse/writeoffs.md#шаг-2--формирование-списка-позиций)

#### Шаг 3 — Выполнение списания

[Списания](domains/warehouse/writeoffs.md#шаг-3--выполнение-списания)

### Участники

[Списания](domains/warehouse/writeoffs.md#участники)

## Флоу 5: Инвентаризация

[Инвентаризация](domains/warehouse/stocktakes.md#флоу-5-инвентаризация)

### Описание

[Инвентаризация](domains/warehouse/stocktakes.md#описание)

### Статусная модель

[Инвентаризация](domains/warehouse/stocktakes.md#статусная-модель)

### Плановые инвентаризации

[Инвентаризация](domains/warehouse/stocktakes.md#плановые-инвентаризации)

### Схема данных

[Инвентаризация](domains/warehouse/stocktakes.md#схема-данных)

### Правило «ячейка авторитетна»

[Инвентаризация](domains/warehouse/stocktakes.md#правило-ячейка-авторитетна)

### Обработка серийных (Unit) товаров

[Инвентаризация](domains/warehouse/stocktakes.md#обработка-серийных-unit-товаров)

### Стандартные товары

[Инвентаризация](domains/warehouse/stocktakes.md#стандартные-товары)

### Пошаговый флоу

[Инвентаризация](domains/warehouse/stocktakes.md#пошаговый-флоу)

#### Шаг 1 — Создание и область (`planned` / `draft`)

[Инвентаризация](domains/warehouse/stocktakes.md#шаг-1--создание-и-область-planned--draft)

#### Шаг 2 — Пересчёт (`inProgress`)

[Инвентаризация](domains/warehouse/stocktakes.md#шаг-2--пересчёт-inprogress)

#### Шаг 3 — Проведение

[Инвентаризация](domains/warehouse/stocktakes.md#шаг-3--проведение)

### Известное ограничение

[Инвентаризация](domains/warehouse/stocktakes.md#известное-ограничение)

### Участники

[Инвентаризация](domains/warehouse/stocktakes.md#участники)

## Массовые действия в списках документов

[Массовые действия](domains/warehouse/batch.md#массовые-действия-в-списках-документов)

### Смена статуса (`POST /api/{module}/batch-transition`)

[Массовые действия](domains/warehouse/batch.md#смена-статуса-post-apimodulebatch-transition)

### Теги (`POST /api/{module}/batch-update-tags`)

[Массовые действия](domains/warehouse/batch.md#теги-post-apimodulebatch-update-tags)
