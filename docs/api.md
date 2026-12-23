# API Conventions & Authentication

There is no hand-written endpoint reference. The endpoint list, request/response shapes and enum values are
generated from the code and would only rot if mirrored here. Read them from:

| Source | What it gives |
|--------|---------------|
| `src/ProjectWarehouse.Server/Controllers/*.cs` | Routes, `[Authorize]`, required permissions, error codes — in the XML `<summary>` / `<remarks>` above each action |
| `src/projectwarehouse.client/src/api/types.gen.ts` | Every DTO and enum, generated from OpenAPI and committed |
| `src/projectwarehouse.client/src/api/sdk.gen.ts` | The typed client — one function per endpoint |
| `https://localhost:7095/scalar` | Browsable OpenAPI UI (dev only, server must be running) |

Behavioural rules that are *not* readable off a signature live in the domain specs — see the index in
[README.md](README.md). This file holds only what is true of every endpoint.

## Transport

Base URL: `https://localhost:7095` (dev) / configured host (prod).

Requests and responses are `application/json`, with three exceptions: `/api/files` upload takes
`multipart/form-data` while its content endpoints and `GET /api/users/{id}/avatar` return raw byte streams,
`POST /api/orders/labels` returns `application/pdf`, and `/api/realtime/stream` returns `text/event-stream`.

Errors always use `AppProblemDetails` — see [errors.md](errors.md) for the envelope and the full code list.

## Common query conventions

- **Pagination**: `page` (default 1), `pageSize` (default 20, max 200; `GET /api/orders` — max 500) → `Paginated<T>`, or
  `PaginatedWithMeta<T, TMeta>` where the list also carries aggregates over the whole filtered set
  (`GET /api/orders` → `OrderListMetaDto`). An aggregate that doubles as a facet ignores its own filter and
  honours every other one — the order status counts ignore `status` and `statuses`, the overdue counts ignore `overdue` — so
  a tab or toggle shows what it would hold if picked.
- **Search**: `searchString` matches against the entity's precomputed `SearchString` column.
- **Sorting**: `sortBy` (per-endpoint enum) plus `sortOrder` (`asc` | `desc`).
- **Multi-value filters**: repeatable params (`itemTypes`, `tagIds`, `catalogItemTypes`) use OR semantics. A tag
  filter comes as a pair: `tagIds` keeps entities carrying any of the tags, `excludedTagIds` (`directExcludedTagIds`
  in analytics) drops entities carrying any of its tags; the pair combines with AND.
- **Read endpoints that POST**: three reads take a body. `POST /api/statistics/stock-movements/pivot` — its
  `metrics` are objects, each an action set plus a direction set plus a tag set per document type, and a list of those
  does not survive a query string in any form worth parsing; the rest of the movement filter travels in the same
  body rather than being split across body and query. `POST /api/statistics/stock-movements/cell` carries one
  such metric for the same reason. `POST /api/catalog/for-select/by-ids` — a selection
  restored from a URL runs to hundreds of ids, which no query string survives; the cap is 500 per request.
- **Day boundaries**: where a timestamp is cut into a calendar day (`/api/events`,
  `/api/statistics/stock-movements/*`, `/api/stock-forecast`), the zone is never a query parameter. It is
  resolved server-side: the warehouse's own `TimeZoneId` when the request is narrowed to one warehouse,
  otherwise the caller's `X-Time-Zone` header (an IANA id, set for every request by the client interceptor),
  otherwise the server's zone. Responses echo the zone that was applied. See
  [stock-forecast-specification.md](stock-forecast-specification.md#резолвер-пояса).

## Authorization

Endpoints requiring authentication carry `[Authorize]` and expect `Authorization: Bearer <accessToken>`.
Most additionally require a permission string present in the JWT claims — see
[permissions.md](permissions.md) for the permission model and the `*_assigned` convention that narrows an
operation to the caller's assigned warehouses.

## Приглашение сотрудника

При создании сотрудника администратор с правом `users.create` может задать пароль сразу
или выбрать приглашение. Во втором случае `POST /api/users/invite` создаёт учётную запись
без пароля и возвращает `userId` и `token`. Администратор копирует ссылку и передаёт её
сотруднику лично. Приложение не отправляет письмо. Любой, у кого есть ссылка, может задать
первый пароль, поэтому её следует передавать по закрытому каналу.

Ссылка действует 24 часа. Пока у пользователя нет пароля, в карточке сотрудника
`isInvitationPending` равен `true`, даже если срок ссылки истёк. С правом `users.reset_password`
можно выпустить новую ссылку через `POST /api/users/{id}/invitation`. При этом меняется
`SecurityStamp`, и предыдущая ссылка теряет силу. Если администратор сам задаст пароль,
принять приглашение или выпустить новое уже нельзя.

Страница `/invite` получает идентификатор и токен из фрагмента адреса после `#`.
Оба запроса доступны без входа и передают эти данные в теле запроса.

* `POST /api/auth/invitation` проверяет ссылку и возвращает логин. Просмотр не расходует приглашение.
* `POST /api/auth/invitation/accept` принимает также `password`. Если пароль не соответствует
  требованиям, сотрудник может повторить попытку по той же ссылке. После ответа `204` ссылка
  недействительна. Сотрудник входит с выбранным паролем на странице входа.

## Сброс пароля по ссылке

Если у сотрудника уже есть пароль, администратор с правом `users.reset_password`
может сменить его вручную или выпустить ссылку в карточке сотрудника.
`POST /api/users/{id}/password-reset-link` возвращает `userId` и `token`.
Администратор копирует ссылку и передаёт её сотруднику по закрытому каналу.
Ссылка действует 24 часа. Повторный выпуск аннулирует предыдущую ссылку.
До смены пароля сотрудник может входить со старым паролем и пользоваться открытыми сеансами.

Страница `/reset-password` читает данные из фрагмента адреса и отправляет их в теле запроса.
`POST /api/auth/password-reset` проверяет ссылку и возвращает логин.
`POST /api/auth/password-reset/accept` принимает также новый пароль.
Оба запроса доступны без входа. Токены приглашения и сброса пароля невзаимозаменяемы.
Ошибка проверки сложности пароля позволяет повторить попытку по той же ссылке.

После успешного сброса по ссылке сотрудник входит заново на всех устройствах.
Сервер в одной транзакции меняет пароль, увеличивает `SecurityVersion` и удаляет
все refresh-токены сотрудника, включая сохранённые ответы ротации.
Вход, обновление сеанса и сброс используют блокировку одной записи пользователя.
Перед выдачей токенов при входе сервер проверяет, что хеш пароля не изменился с момента
проверки пароля. Смена пароля вручную также аннулирует ссылку.

## JWT authentication

Access tokens are short-lived (15 min by default). Refresh tokens are long-lived (7 days), stored in the
database as a hash, and rotated on every use: `/api/auth/refresh` revokes the presented token and issues a new
pair. `/api/auth/logout` revokes without reissuing, and only a token belonging to the caller.

### Login protection

Guessing is bounded by a rate limit, not by a per-account lockout. `/api/auth/login` carries the `login`
policy: a fixed window of 30 requests per minute per client address, answering **429 `tooManyRequests`**. The
partition is the remote address, so a site behind one NAT shares a window — the limit is sized for a floor of
people mistyping a password, not for one browser. `/api/auth/refresh` is not rate limited; it is already gated
by a 512-bit opaque token.

**There is deliberately no account lockout.** Locking an account on failed attempts hands anyone who knows a
username a way to keep that account shut, and a locked response is itself an answer to "does this login
exist". Both are worse than the guessing the lockout would prevent, which the rate limit already bounds.

Login is therefore a plain 401 `invalidCredentials` for both an unknown username and a wrong password. Neither
path writes anything, and the unknown-username path verifies against a throwaway hash so the two spend the
same PBKDF2 work — they are indistinguishable by response body and by timing.

### Access token claims

| Claim | Value |
|-------|-------|
| `sub` | User ID (Guid) |
| `name` | Username |
| `email` | Email (optional) |
| `given_name` | First name (optional) |
| `family_name` | Last name (optional) |
| `security_version` | Integer version counter |
| `permission` | One claim per permission (`"users.view"`, etc.) |

Permissions are baked into the token, which is why changing them has to invalidate it.

### SecurityVersion — token invalidation

`ApplicationUser.SecurityVersion` is an integer counter stored in the database and cached in
`SecurityVersionStore` (a singleton in-memory `ConcurrentDictionary<Guid, int>`).

On every authenticated request `JwtBearerEvents.OnTokenValidated` compares the token's `security_version`
claim against the store and calls `ctx.Fail("TOKEN_OUTDATED")` on a mismatch.

The counter is bumped when a role's permissions change (all users holding that role), when a user's direct
permissions change, and when a user's role assignment changes.

A user that no longer exists resolves to `SecurityVersionStore.NoSuchUser` (`-1`), a value no token can carry,
so deleting a user invalidates their outstanding access tokens immediately rather than at expiry. The store
also carries a generation counter: a read that began before an invalidation does not publish the value it
fetched, so a bump landing mid-read cannot be cached away.

**A failed token produces a bare 401 — there is no `AppProblemDetails` body and no `tokenOutdated` code on the
wire.** `ErrorCode.TokenOutdated` exists in the enum and has a client-side message, but nothing emits it; do not
write a client that branches on it.

При ответе 401 клиент пытается обновить сеанс и после успеха повторяет запрос один раз.
Если сервер отклоняет текущий refresh-токен с кодом 4xx, клиент очищает сеанс.
При сетевой ошибке или ответе 5xx токены сохраняются. Если за время запроса пользователь
вышел или сменил сеанс, клиент отбрасывает запоздавший ответ и не повторяет исходный запрос.

**Restart behaviour**: the store starts empty; the first request per user loads the version from the DB once,
then serves from memory for the lifetime of the process. Existing tokens survive a restart.

> ⚠️ **Single-instance only.** The in-memory dictionary is not shared across processes. Horizontal scaling
> requires replacing `SecurityVersionStore` with a distributed cache (Redis or similar), otherwise a bump on
> one instance leaves the others accepting the old token.

### Refresh token lifecycle

The token handed to the client is 64 bytes of CSPRNG output, base64url-encoded. `TokenHash` is its SHA-256,
hex-encoded under a unique index. At 512 bits of entropy no salt is needed. The row also carries `ExpiresAt`
and `RevokedAt`; `IsActive = !IsRevoked && !IsExpired`.

Refresh and logout run in transactions and lock the user's row with `IEntityLockService`. Refresh reads the
token after acquiring that lock, issues the replacement, revokes the original and stores
`RotationResponseProtected` in one commit. A failure rolls back all those writes. Logout matches on both
`UserId` and the hash, then follows the encrypted replacement IDs to revoke the active token in that rotation
chain. The user lock serializes logout with refresh, so a lost rotation response or a concurrent refresh
cannot leave a recoverable session after logout. Repeated logout is idempotent and preserves the user's
other session chains. Recovery responses remain stored with their rows, but a revoked replacement fails
the recovery check. Reuse invalidation increments `SecurityVersion` and revokes the user's active refresh
tokens in the same transaction, then evicts the in-process version cache after commit.

**Lost-response recovery.** For `Jwt:RefreshTokenRecoverySeconds` after rotation (300 seconds by default),
presenting the original token returns the same access/refresh pair. The replacement refresh token must still
be active, the user's `SecurityVersion` must match the issued pair, and its access token must not have
expired. `expiresIn` is the remaining access-token lifetime, not a fresh lifetime. Recovery does not rotate
again or extend the recovery window. A consumed or logged-out replacement cannot be recovered, and that
rejected recovery does not revoke other sessions within the window.

`RotationResponseProtected` contains the pair, replacement row ID, security version and access expiry,
encrypted and authenticated with ASP.NET Core Data Protection under a dedicated purpose. Plaintext tokens
are never stored or logged. Recovery survives process restarts through the persisted key ring configured
by `Marketplaces:KeyRingPath`; a database dump without that key ring does not yield usable tokens. The
encrypted response is retained with its token row until GC, but accepted only within the recovery window.

**Reuse detection.** A revoked token outside its recovery window triggers account-wide invalidation and
the generic `refreshTokenInvalid` response. Revocations without a recovery response have a fixed 10-second
`ReuseGracePeriod`; a replay inside it is rejected without account-wide invalidation. An unknown hash or
an expired token that was never revoked is rejected without invalidation. Reuse is a suspicious replay,
not proof of theft: a response lost during a longer network outage can also leave a legitimate client
holding a revoked token.

Refresh logs distinguish issuance, rotation, recovery, rejected recovery, expiry, unknown tokens and reuse.
They carry token row IDs, user ID, expiry, revocation time and age, replacement ID, recovery deadline and
the number of sessions revoked where applicable. The refresh controller adds client address and user agent;
request and trace IDs link the records. Token values, hashes and encrypted responses are not logged.

Rotation leaves a dead row behind every access-token lifetime, so `RefreshTokensGcJob` (Quartz, cron
`Jwt:RefreshTokenGcCron`) deletes rows past `ExpiresAt` by more than `Jwt:RefreshTokenRetentionDays` (30 by
default). Expiry alone decides — a revoked row is unusable either way — and the retention window keeps recent
sessions readable, since these rows are the only trace a session leaves. Like the data-files GC it takes a
Postgres advisory lock, so two instances cannot collide.

### Dev API token

In Development, `Dev:ApiToken` (`appsettings.Development.json`, `dev-api-token` by default) is a fixed bearer
string for scripts and Scalar — no login, no refresh:

```
curl -H "Authorization: Bearer dev-api-token" https://localhost:7095/api/auth/me
```

The `BearerOrDevApiToken` policy scheme sends a request to `DevApiTokenAuthenticationHandler` when it comes from
a loopback address, carries no `X-Forwarded-For` (nor the `X-Original-For` that `UseForwardedHeaders` leaves in
its place), and its `Authorization` header equals that string (compared in constant time); every other request
goes to JWT bearer, so the token sent from another machine or through a proxy is a plain 401. The handler authenticates as
the seed admin (`Seed:AdminUsername`) and builds its principal with `ITokenService.BuildClaimsAsync` on every
request, so it follows permission changes immediately. The principal carries every claim an access token does
except `exp`: it never expires, and its `security_version` claim is present but not checked. Scalar
has the token prefilled on the `Bearer` scheme.

Outside Development the key is ignored and nothing but JWT bearer is registered. An empty `Dev:ApiToken`
switches the token off in Development too.

### Configuration

```json
"Jwt": {
  "Issuer": "ProjectWarehouse",
  "Audience": "ProjectWarehouse",
  "AccessTokenExpirationMinutes": 15,
  "RefreshTokenExpirationDays": 7,
  "RefreshTokenRecoverySeconds": 300,
  "RefreshTokenRetentionDays": 30,
  "RefreshTokenGcCron": "0 45 3 * * ?",
  "RefreshTokenGcBatchSize": 5000,
  "SecretKey": "..."
}
```

`SecretKey` must come from an environment variable or user secrets outside development. The three
`RefreshTokenGc*` values drive `RefreshTokensGcJob`; the batch size bounds one `DELETE` statement, and the job
keeps issuing them until a batch comes back short.

`AspNetUsers` still carries Identity's `LockoutEnabled`, `LockoutEnd` and `AccessFailedCount` columns. Nothing
reads them — the counters are `SignInManager`'s, and login goes through `UserManager.CheckPasswordAsync`. Wiring
`SignInManager.PasswordSignInAsync` in anywhere would silently reintroduce the lockout described above.
