# Спецификация интеграции с маркетплейсами

[Карта раздела и ссылки на код](domains/marketplaces/README.md)

## Обзор

[Обзор](domains/marketplaces/README.md#обзор)

## Ozon Seller API — исходные данные

[Методы Ozon Seller API](domains/marketplaces/ozon.md#ozon-seller-api--исходные-данные)

### Используемые методы

[Методы Ozon Seller API](domains/marketplaces/ozon.md#используемые-методы)

### Формирование этикеток

[Методы Ozon Seller API](domains/marketplaces/ozon.md#формирование-этикеток)

### Как Ozon представляет цвета и размеры

[Методы Ozon Seller API](domains/marketplaces/ozon.md#как-ozon-представляет-цвета-и-размеры)

### Методы для будущих этапов

[Методы Ozon Seller API](domains/marketplaces/ozon.md#методы-для-будущих-этапов)

## Генерация C#-клиента

[Генерация клиентов и аутентификация](domains/marketplaces/clients.md#генерация-c-клиента)

### Проблема

[Генерация клиентов и аутентификация](domains/marketplaces/clients.md#проблема)

### Конвейер

[Генерация клиентов и аутентификация](domains/marketplaces/clients.md#конвейер)

### Клиент Wildberries

[Генерация клиентов и аутентификация](domains/marketplaces/clients.md#клиент-wildberries)

### Клиент Yandex Market

[Генерация клиентов и аутентификация](domains/marketplaces/clients.md#клиент-yandex-market)

### Клиент Avito

[Генерация клиентов и аутентификация](domains/marketplaces/clients.md#клиент-avito)

### Аутентификация и устойчивость

[Генерация клиентов и аутентификация](domains/marketplaces/clients.md#аутентификация-и-устойчивость)

### Новые пакеты

[Генерация клиентов и аутентификация](domains/marketplaces/clients.md#новые-пакеты)

## Хранение учётных данных

[Учётные данные и модель данных](domains/marketplaces/model.md#хранение-учётных-данных)

### Шифрование

[Учётные данные и модель данных](domains/marketplaces/model.md#шифрование)

### Правила обращения с ключом

[Учётные данные и модель данных](domains/marketplaces/model.md#правила-обращения-с-ключом)

## Модель данных

[Учётные данные и модель данных](domains/marketplaces/model.md#модель-данных)

### Аккаунт маркетплейса (`MarketplaceAccount`)

[Учётные данные и модель данных](domains/marketplaces/model.md#аккаунт-маркетплейса-marketplaceaccount)

### Склад маркетплейса (`MarketplaceWarehouse`)

[Учётные данные и модель данных](domains/marketplaces/model.md#склад-маркетплейса-marketplacewarehouse)

### Карточка маркетплейса (`MarketplaceCard`)

[Учётные данные и модель данных](domains/marketplaces/model.md#карточка-маркетплейса-marketplacecard)

### Заказ маркетплейса (`MarketplaceOrder`)

[Учётные данные и модель данных](domains/marketplaces/model.md#заказ-маркетплейса-marketplaceorder)

### Грузоместо (`MarketplaceParcel`)

[Учётные данные и модель данных](domains/marketplaces/model.md#грузоместо-marketplaceparcel)

### Запуск синхронизации (`MarketplaceSyncRun`)

[Учётные данные и модель данных](domains/marketplaces/model.md#запуск-синхронизации-marketplacesyncrun)

### Перечисления

[Учётные данные и модель данных](domains/marketplaces/model.md#перечисления)

### Связь с существующим доменом

[Учётные данные и модель данных](domains/marketplaces/model.md#связь-с-существующим-доменом)

## Провайдер-абстракция

[Контракт провайдера и получение этикеток](domains/marketplaces/providers.md#провайдер-абстракция)

#### Неготовность этикетки — не ошибка

[Контракт провайдера и получение этикеток](domains/marketplaces/providers.md#неготовность-этикетки--не-ошибка)

## Алгоритм синхронизации

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#алгоритм-синхронизации)

### Общие правила

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#общие-правила)

### Реквизиты продавца

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#реквизиты-продавца)

### Склады

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#склады)

### Карточки

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#карточки)

### Склады, остатки и карточки Yandex Market

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#склады-остатки-и-карточки-yandex-market)

### Остатки и карточки Avito

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#остатки-и-карточки-avito)

### Склады, остатки и карточки Wildberries

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#склады-остатки-и-карточки-wildberries)

### Правило автосопоставления (`MarketplaceAutoMapRule`)

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#правило-автосопоставления-marketplaceautomaprule)

### Автосопоставление

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#автосопоставление)

#### Ручной запуск

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#ручной-запуск)

### Допустимые цели маппинга

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#допустимые-цели-маппинга)

### Архивная позиция каталога

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#архивная-позиция-каталога)

### Планировщик

[Синхронизация и сопоставление карточек](domains/marketplaces/sync.md#планировщик)

## API

[API, права и журнал изменений](domains/marketplaces/api.md#api)

### Права

[API, права и журнал изменений](domains/marketplaces/api.md#права)

### Коды ошибок

[API, права и журнал изменений](domains/marketplaces/api.md#коды-ошибок)

### Changelog

[API, права и журнал изменений](domains/marketplaces/api.md#changelog)

## Фронтенд

[Работа с магазином в интерфейсе](domains/marketplaces/workflow.md#фронтенд)

## Базовый флоу пользователя

[Работа с магазином в интерфейсе](domains/marketplaces/workflow.md#базовый-флоу-пользователя)

### Шаг 1 — Подключение магазина

[Работа с магазином в интерфейсе](domains/marketplaces/workflow.md#шаг-1--подключение-магазина)

### Шаг 2 — Первая синхронизация

[Работа с магазином в интерфейсе](domains/marketplaces/workflow.md#шаг-2--первая-синхронизация)

### Шаг 3 — Привязка складов

[Работа с магазином в интерфейсе](domains/marketplaces/workflow.md#шаг-3--привязка-складов)

### Шаг 4 — Привязка карточек

[Работа с магазином в интерфейсе](domains/marketplaces/workflow.md#шаг-4--привязка-карточек)

### Шаг 5 — Повседневная работа

[Работа с магазином в интерфейсе](domains/marketplaces/workflow.md#шаг-5--повседневная-работа)

## Конфигурация и развёртывание

[Настройка и развёртывание](domains/marketplaces/configuration.md#конфигурация-и-развёртывание)

## Отложено

[Решения и открытые вопросы](domains/marketplaces/decisions.md#отложено)

## Принятые решения

[Решения и открытые вопросы](domains/marketplaces/decisions.md#принятые-решения)

## Открытые вопросы

[Решения и открытые вопросы](domains/marketplaces/decisions.md#открытые-вопросы)
