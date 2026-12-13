# Шлюз складской сети для 3D-принтеров

## Назначение

ESP32-C3 Super Mini подключается к Wi-Fi склада как клиент и открывает исходящее WSS-соединение с облачной WMS. По этому соединению WMS передаёт команды и получает ответы. Шлюз обращается к принтерам в локальной сети. Для работы нужны доступ к домену WMS и сетевая доступность принтера с ESP.

Шлюз выполняет HTTP- и UDP-операции. WMS формирует запросы FlashForge с IP и реквизитами, полученными от оператора, и возвращает ответ принтера. Состояния прогонов описаны в [спецификации планирования 3D-печати](print-planning-specification.md#9-связь-с-принтерами).

## Прошивка и первичная настройка

Прошивка пишется на C с ESP-IDF и располагается в `firmware/warehouse-gateway/` в репозитории ProjectWarehouse. Серверная часть WSS и интеграция с принтерами находятся в `src/ProjectWarehouse.Server/`.

Для всех плат ESP32-C3 Super Mini с 4 МиБ flash используется одна сборка. В терминале ESP-IDF 5.5.6
откройте `firmware/warehouse-gateway` и выполните:

```text
idf.py build
idf.py -p COM7 flash monitor
```

Замените `COM7` на USB-порт платы, например `/dev/ttyACM0` в Linux. В последовательной консоли
с отключённым локальным эхом введите `setup` и нажмите Enter. Приглашения консоли выводятся на английском.
Укажите SSID, пароль Wi-Fi,
домен WMS (например, `wms.example.com` или `https://wms.example.com`) и токен, выданный при
регистрации шлюза. Для открытой Wi-Fi сети оставьте пароль пустым. Последнее поле — CIDR
подсети принтеров для HTTP, например `192.168.20.0/24`. Пустое поле выбирает подсеть
Wi-Fi шлюза. После сохранения в NVS плата перезапускается и соединяется с WMS. Сеть и токен
можно изменить повторным вызовом `setup`. Секреты вводятся без отображения и не выводятся
в логи. [USB-консоль ESP32-C3](https://docs.espressif.com/projects/esp-idf/en/latest/esp32c3/api-guides/usb-serial-jtag-console.html)

## Управление из WMS

Кнопка **«Шлюзы»** в шапке **3D-печать → Принтеры** открывает боковую панель. В ней доступны склады, на которых пользователь может управлять печатью. Если склад выбран в фильтре принтеров и доступен для управления, панель открывается на нём.

При регистрации шлюза панель показывает токен, который нужно сохранить для команды `setup`
в USB-консоли ESP32. Пока панель открыта, статус устройств обновляется каждые пять секунд.
Для шлюза в сети можно запустить поиск принтеров и скопировать IP-адреса ответивших устройств.
Отзыв токена требует подтверждения и отключает шлюз.

## Доверие и авторизация

- ESP синхронизирует время через SNTP (`pool.ntp.org`, UDP/123) перед первым подключением и проверяет имя сервера и цепочку TLS по встроенному набору корневых сертификатов ESP-IDF. WSS использует доменное имя WMS. TLS-сертификат Let’s Encrypt и его закрытый ключ размещаются на сервере. [Набор корневых сертификатов ESP-IDF](https://docs.espressif.com/projects/esp-idf/en/stable/esp32c3/api-reference/protocols/esp_crt_bundle.html)
- WMS выдаёт каждой ESP отдельный случайный 256-битный токен и хранит его хеш. При установлении WSS ESP передаёт токен в `Authorization: Bearer …`. До принятия соединения WMS проверяет токен и определяет устройство и привязанный склад. При отзыве токена WMS закрывает активное соединение и отклоняет новые подключения с этим токеном.
- WMS проверяет права пользователя на складе перед отправкой команды и принимает IPv4 из диапазонов RFC 1918 в обычной записи из четырёх десятичных октетов. ESP также проверяет, что адрес является unicast-адресом разрешённой подсети. По умолчанию ESP определяет подсеть по IP и маске Wi-Fi-интерфейса. При размещении принтеров в отдельном доступном VLAN используется явно настроенная целевая подсеть для HTTP. UDP broadcast предназначен для локального сегмента шлюза.

## Контракт прошивки `warehouse-gateway.v1`

Прошивке для WSS нужен токен устройства. Идентификатор `gateway.id` используется в API WMS для управления устройством.

### Подключение устройства

Шлюз открывает WebSocket по `wss://<домен WMS>/api/print-planning/warehouse-gateways/connect` c HTTP/1.1 upgrade и двумя заголовками:

```http
Authorization: Bearer <64 hex-символа>
Sec-WebSocket-Protocol: warehouse-gateway.v1
```

| Ответ WMS | Действие прошивки |
| --- | --- |
| `101 Switching Protocols` с подпротоколом `warehouse-gateway.v1` | Начать приём команд. Первое прикладное сообщение посылает WMS. |
| `400 Bad Request` | Проверить WebSocket upgrade и подпротокол. |
| `401 Unauthorized` | Запросить у оператора действующий токен через `setup`. |
| `404 Not Found` | Проверить путь и настройку `Features:PrintPlanning:Enabled` на WMS. |
| `409 Conflict` | Подключение с этим токеном уже открыто. Повторить попытку с задержкой. |

WMS использует WebSocket Ping с интервалом 20 секунд и ждёт Pong до 10 секунд. Обработка управляющих кадров должна продолжаться во время записи файла в принтер и ожидания UDP-ответов. При потере Wi-Fi или WSS прошивка закрывает локальные сокеты, сбрасывает текущую команду и переподключается с задержкой.

Обратный прокси должен пропускать WebSocket upgrade и заголовки подключения к WMS. Сессии хранятся в процессе WMS, поэтому команды, подключения и отзыв токенов обслуживает один экземпляр backend. [Проксирование WebSocket в nginx](https://nginx.org/en/docs/http/websocket.html)

Для маршрута `/upload` настройка nginx `client_max_body_size` должна вмещать файл и служебные поля multipart, например `33m`. Значение `proxy_read_timeout` должно превышать 180 секунд, например `200s`. [Лимит тела запроса](https://nginx.org/en/docs/http/ngx_http_core_module.html#client_max_body_size) · [Таймаут чтения ответа](https://nginx.org/en/docs/http/ngx_http_proxy_module.html#proxy_read_timeout)

В локальной среде эмулятор подключается напрямую к backend по `wss://localhost:7095/api/print-planning/warehouse-gateways/connect`.

### Порядок сообщений

| Текстовая команда WMS | Следующие сообщения WMS | Один текстовый ответ ESP |
| --- | --- | --- |
| `http.request` | Бинарные сообщения с телом, суммарно `bodyLength` байт | `http.result` или `error` |
| `udp.discover` | — | `udp.result` или `error` |

Каждая команда и каждый ответ занимают одно текстовое WebSocket-сообщение с объектом UTF-8 JSON. Имена полей чувствительны к регистру. `requestId` — UUID в строковом формате с дефисами. ESP копирует его в итоговый ответ. Одно устройство обрабатывает одну команду за раз. Серверный таймер `timeoutMs` стартует перед отправкой команды и включает передачу тела и ожидание результата.

| Состояние ESP | Действие |
| --- | --- |
| Ожидание | Собрать полное текстовое сообщение, разобрать JSON и запомнить `requestId`. |
| Передача HTTP-тела | Считать принятые и записанные байты, пока принтеру не передано ровно `bodyLength`. Частичную запись учитывать по фактически записанным байтам. |
| Ожидание HTTP-ответа или сбор UDP-ответов | Уложиться в бюджет команды и сформировать итоговое сообщение. |
| Отправка результата | Отправить один текстовый ответ и вернуться в ожидание. Если отправить ответ невозможно или потеряно состояние команды, закрыть WSS. |

Одно сообщение может приходить несколькими частями. JSON разбирается после получения всего сообщения. Бинарные части можно передавать в HTTP по мере получения. При таймауте или отмене команды WMS закрывает WSS. Новое подключение начинает работу с чистого состояния.

| Операция из API WMS | Команда v1 | Значения в текущей WMS |
| --- | --- | --- |
| `/detail` | `http.request` | `POST /detail`, TCP `8898`, `timeoutMs: 10000` |
| `/upload` | `http.request` | `POST /uploadGcode`, TCP `8898`, `timeoutMs: 180000` |
| `/discover` | `udp.discover` | UDP `48899`, `waitMs: 1500`, `timeoutMs: 5000` |

### Лимиты v1

| Данные | Предел |
| --- | --- |
| Бинарное сообщение с частью HTTP-тела | 4096 байт |
| Файл G-code | 32 МиБ. Полное HTTP-тело больше на размер multipart-обрамления. |
| HTTP-тело в ответе ESP до Base64 | 32 КиБ |
| Заголовки HTTP в ответе ESP | До 32 пар. Имя от 1 до 128 символов, значение до 1024. |
| UDP-ответы ESP | До 32 датаграмм по 1024 байта каждая до Base64 |
| Полный UTF-8 JSON-ответ ESP | 64 КиБ, включая Base64, заголовки и поля JSON |

Лимит полного JSON применяется дополнительно к лимитам отдельных полей. Например, HTTP-тело на 32 КиБ после Base64 занимает 43 692 байта без остальных полей.

### HTTP

Пример команды для Adventurer 5M:

```json
{"type":"http.request","requestId":"fe3e3174-8e42-4fc7-a63c-5362a024a16d","timeoutMs":10000,"ip":"192.168.1.42","port":8898,"method":"POST","path":"/detail","headers":{"Content-Type":"application/json"},"bodyLength":37}
```

Для примера выше WMS отправляет одним бинарным сообщением тело `{"serialNumber":"SN","checkCode":"C"}` длиной 37 байт. Меньший блок возможен в любой позиции. При `bodyLength: 0` бинарных сообщений нет. ESP открывает HTTP-соединение к `ip:port`, использует `method`, `path` и переданные заголовки, выставляет HTTP `Content-Length` по `bodyLength` и записывает тело с ограниченным буфером.

```json
{"type":"http.result","requestId":"fe3e3174-8e42-4fc7-a63c-5362a024a16d","statusCode":200,"headers":{"Content-Type":"application/json"},"body":"eyJjb2RlIjowfQ=="}
```

`statusCode` — финальный HTTP-статус от 200 до 599. Ответы принтера 3xx, 4xx и 5xx передаются как `http.result`. Для 3xx ESP возвращает `Location`, если он есть, без перехода по указанному адресу. `body` содержит стандартный Base64 с заполнением, для пустого тела используется `""`. Пустой набор заголовков передаётся как `{}`. При превышении лимита ESP отправляет `error` с кодом `response_too_large`.

#### Пример потоковой загрузки G-code

WMS формирует multipart и передаёт в ESP готовые байты. `fileSize` — размер самого файла, `bodyLength` — размер всего multipart. [FlashForge HTTP API](https://github.com/Parallel-7/flashforge-api-docs/wiki/HTTP-REST-API#uploadgcode---upload-file)

```json
{"type":"http.request","requestId":"774860b7-ab5e-4691-a415-51457c3ff11b","timeoutMs":180000,"ip":"192.168.1.42","port":8898,"method":"POST","path":"/uploadGcode","headers":{"Content-Type":"multipart/form-data; boundary=0123456789abcdef0123456789abcdef","serialNumber":"SN","checkCode":"C","fileSize":"4","printNow":"false","levelingBeforePrint":"false"},"bodyLength":195}
```

Для файла `test.gcode` с содержимым `G28\n` после команды идут три бинарных сообщения. Ниже тело каждого записано как JSON-строка, чтобы показать точные байты, включая концы строк. По WSS передаются декодированные байты этих строк.

```json
[
  "--0123456789abcdef0123456789abcdef\r\nContent-Disposition: form-data; name=\"gcodeFile\"; filename=\"test.gcode\"\r\nContent-Type: application/octet-stream\r\n\r\n",
  "G28\n",
  "\r\n--0123456789abcdef0123456789abcdef--\r\n"
]
```

Если принтер стал недоступен до конца передачи, ESP закрывает HTTP-соединение. Чтобы сохранить WSS, ESP дочитывает и отбрасывает хвост тела до `bodyLength`, затем отправляет `error`. Если дочитать данные в пределах таймаута нельзя, ESP закрывает WSS.

### UDP

```json
{"type":"udp.discover","requestId":"a00e7d0f-5b74-4aed-8c11-b25db4fc77fa","timeoutMs":5000,"port":48899,"payload":"AA==","waitMs":1500}
```

ESP вычисляет адрес broadcast по IP и маске Wi-Fi-интерфейса. С одного UDP-сокета с разрешённым broadcast отправляет декодированный `payload` на `port` и собирает ответы в течение `waitMs` после отправки. В примере `AA==` декодируется в один байт `0x00`. Бинарных сообщений после команды нет.

```json
{"type":"udp.result","requestId":"a00e7d0f-5b74-4aed-8c11-b25db4fc77fa","datagrams":[{"ip":"192.168.1.42","port":48899,"payload":"AA=="}]}
```

`ip` и `port` — адрес и порт отправителя. `payload` — Base64 содержимого UDP-пакета, в примере условный. ESP возвращает до 32 пакетов размером до 1024 байт каждый и пропускает пакеты большего размера. Если никто не ответил, `datagrams` — пустой массив. [FlashForge Discovery Protocol](https://github.com/Parallel-7/flashforge-api-docs/wiki/Discovery-Protocol)

### Ошибки

```json
{"type":"error","requestId":"fe3e3174-8e42-4fc7-a63c-5362a024a16d","code":"connection_failed"}
```

`code` — от 1 до 64 ASCII-букв, цифр или подчёркиваний. WMS возвращает его в `errors.root[0].args.gatewayCode` с HTTP 502. Для прошивки подходят следующие коды:

| Код | Условие |
| --- | --- |
| `invalid_target` | HTTP-цель вне разрешённой подсети или адрес цели не является unicast. |
| `connection_failed` | Ошибка открытия TCP-соединения или обмена HTTP с принтером. |
| `timeout` | Локальная операция исчерпала время, пока WSS ещё доступен для ответа. |
| `response_too_large` | HTTP-ответ выходит за лимиты v1. |
| `udp_failed` | UDP-сокет не удалось открыть, настроить или использовать. |

WMS закрывает WSS при ответе без активной команды, повторном ответе, чужом `requestId`, бинарном ответе, неожиданном типе или невалидном результате.

Шлюз выполняет каждую команду одной попыткой. Если связь оборвалась после отправки запроса и результат неизвестен, WMS сверяет состояние принтера перед повтором команды, меняющей его состояние. Для запуска прогона действуют правила сверки из спеки планирования печати.

## Подготовка к проверке

Операции регистрации и проверки требуют `print_planning.manage` или `print_planning.manage_assigned` для выбранного склада и обычного токена пользователя WMS. В локальной среде доступен [dev API token](api.md#dev-api-token).

1. Выполнить `POST /api/print-planning/warehouses/{warehouseId}/gateways` с JSON `{"name":"ESP32 склада"}`. Из ответа сохранить `gateway.id` и `token`. Токен выдаётся один раз. Для замены токена отозвать старую регистрацию через `DELETE …/gateways/{id}` и зарегистрировать устройство.
2. Передать прошивке домен WMS и выданный токен. Убедиться, что в `GET …/gateways` у устройства `isOnline: true`.
3. К адресу `…/gateways/{id}` добавить `/detail`, `/discover` или `/upload` и отправить `POST`. Для `/detail` тело JSON содержит `ip`, `serialNumber` и `checkCode`. Для `/discover` тело не требуется. Для `/upload` передать те же три поля в `multipart/form-data` вместе с полем `file`. Допустим файл `.gcode` до 32 МиБ с буквами ASCII, цифрами, точкой, дефисом или подчёркиванием в имени. WMS задаёт `printNow: false`.

Для HTTP-команд ответ WMS содержит статус самого принтера в `statusCode` и тело в `body` в Base64. При проверке FlashForge нужно декодировать тело и проверить его поле `code`. Ошибка связи со шлюзом возвращается как отдельный HTTP-ответ WMS.

### Команды для ручной проверки

В Bash задайте `WMS_URL` с адресом HTTPS-сервера, `WAREHOUSE_ID` с UUID склада и `WMS_USER_TOKEN` с токеном пользователя. Для локального backend используется `https://localhost:7095` и доверенный сертификат разработки.

```bash
gateways="$WMS_URL/api/print-planning/warehouses/$WAREHOUSE_ID/gateways"
curl -sS -X POST "$gateways" -H "Authorization: Bearer $WMS_USER_TOKEN" \
  -H 'Content-Type: application/json' --data '{"name":"ESP32 для проверки"}'
```

Сохраните `token` из ответа для настройки ESP и задайте `GATEWAY_ID` равным `gateway.id`. После подключения шлюза можно отправить команды ниже. Укажите адрес принтера и его реквизиты в `PRINTER_IP`, `PRINTER_SN`, `PRINTER_CODE`.

```bash
curl -sS "$gateways" -H "Authorization: Bearer $WMS_USER_TOKEN"

curl -sS -X POST "$gateways/$GATEWAY_ID/discover" \
  -H "Authorization: Bearer $WMS_USER_TOKEN"

jq -n --arg ip "$PRINTER_IP" --arg serialNumber "$PRINTER_SN" --arg checkCode "$PRINTER_CODE" \
  '{ip: $ip, serialNumber: $serialNumber, checkCode: $checkCode}' |
  curl -sS "$gateways/$GATEWAY_ID/detail" -H "Authorization: Bearer $WMS_USER_TOKEN" \
    -H 'Content-Type: application/json' --data-binary @-

curl -sS "$gateways/$GATEWAY_ID/upload" -H "Authorization: Bearer $WMS_USER_TOKEN" \
  --form-string "ip=$PRINTER_IP" --form-string "serialNumber=$PRINTER_SN" \
  --form-string "checkCode=$PRINTER_CODE" --form 'file=@test.gcode'
```

## Проверка на Adventurer 5M

1. Выполнить `POST /detail` через WMS и ESP до принтера на порту `8898`. Сам `/detail` уже проверен при прямом обращении к принтеру. Этот шаг проверяет путь через шлюз.
2. Передать тестовый G-code через `POST /uploadGcode` с `printNow: false` и проверить, что файл появился на принтере.
3. Проверить UDP-обнаружение и получение ответа с IP принтера.
