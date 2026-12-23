<div align="center">
    <img width="150" height="150" src="src/projectwarehouse.client/public/readme-logo.png" alt="Logo">
    <h1 align="center"><b>ProjectWarehouse</b></h1>
    <p align="center">
        Система управления складом: <b>приёмки, остатки, заказы и маркетплейсы</b> — ASP.NET Core 10 Web API + React (Vite) SPA, PostgreSQL через Docker Compose.
    </p>
</div>
<br/>

## Стек

- **Backend:** ASP.NET Core 10, EF Core 9, Npgsql, Serilog, AutoMapper
- **Frontend:** React 19, Vite, MUI, React Router
- **БД:** PostgreSQL 17

## Зависимости

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [Node.js 20+](https://nodejs.org/)
- [Docker Desktop](https://www.docker.com/products/docker-desktop/)

---

## Локальная разработка

### 1. Переменные окружения

```bash
cp .env.example .env
```

### 2. Запустить PostgreSQL

```bash
docker compose up postgres -d
```

### 3. User Secrets (первый запуск)

JWT-ключ и пароль администратора хранятся в user secrets, не в репозитории:

```bash
cd src/ProjectWarehouse.Server
dotnet user-secrets set "Jwt:SecretKey" "your-secret-min-32-chars-here!!"
dotnet user-secrets set "Seed:AdminPassword" "YourAdminPassword1!"
```

`Seed:AdminUsername` по умолчанию `admin`.

### 4. Установить зависимости фронта

```bash
cd src/projectwarehouse.client
npm install
```

### 5. Запустить бэкенд

```bash
cd src/ProjectWarehouse.Server
dotnet run
```

Миграции применяются автоматически при старте. ASP.NET автоматически поднимает Vite dev-сервер через SPA Proxy.

- API: https://localhost:7095
- Vite dev: https://localhost:5173

---

## Docker (полный стек)

```bash
# Dev
docker compose up --build

# Prod
docker compose -f docker-compose.prod.yml up -d
```

В режиме разработки приложение доступно на http://localhost:4587.
Для запуска на проде задайте `REGISTRY_HOST`, `SERVER_IMAGE_TAG` и секреты из `.env.example` в `.env`.
Внешние порты на проде задаются в этом файле через `SERVER_PORT` для приложения и `POSTGRES_PORT` для PostgreSQL.
Если переменные отсутствуют или пусты, Compose публикует порты `8001` и `5433` соответственно.
Внутри сети Compose приложение подключается к PostgreSQL по адресу `postgres:5432`.
Для отдельного файла настроек передайте `--env-file .env.prod`.

Образ собирается из `src/ProjectWarehouse.Server/Dockerfile` в две стадии: SDK-стадия
восстанавливает NuGet-пакеты и `npm ci`, затем `dotnet publish` собирает бэкенд и
через ProjectReference на `.esproj` прогоняет vite-сборку клиента в `wwwroot`.
Финальный образ — `aspnet:10.0` с непривилегированным пользователем, каталогами
`/keys` и `/data/files` под volume-монтирование и `HEALTHCHECK` на `GET /health`.
Сборка требует BuildKit: используются cache-mount'ы для `~/.nuget/packages` и `~/.npm`.

---

## Создание миграций

```bash
dotnet ef migrations add <MigrationName> --project src/ProjectWarehouse.Server
```

Применяются автоматически при следующем запуске сервера. Для ручного применения без запуска:

```bash
dotnet ef database update --project src/ProjectWarehouse.Server
```

---

## Нативный клиент (Android / ТСД)

Приложение можно упаковать в Android APK через Capacitor для работы на ТСД АТОЛ Smart Slim (Android 7).

Подробнее: [docs/native-client.md](docs/native-client.md)

```bash
cd src/projectwarehouse.client
npm run build
npx cap sync
npx cap open android
```

---

## Линтинг фронта

```bash
cd src/projectwarehouse.client
npm run eslint       # проверка
npm run eslint:fix   # автофикс
npm run prettier     # проверка форматирования
npm run prettier:fix # автофикс форматирования
```
