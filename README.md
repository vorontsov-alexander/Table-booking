# Table Booking

Backend для бронирования столов в ресторане. Два независимо запускаемых сервиса на C# и ASP.NET Core (.NET 10), PostgreSQL 17, Kafka в режиме KRaft и Redis 7.

Веб-приложение «Тихий сад» работает поверх Booking API. Гость выбирает дату, время и стол на схеме, подтверждает бронь, находит её по коду или отменяет в разделе «Мои брони».

| Сервис | Что делает | Данные |
| --- | --- | --- |
| Booking API · 8080 | Каталог, поиск свободных столов, создание и отмена брони | БД `booking`, Redis |
| Notifications API · 8081 | Читает Kafka и показывает журнал уведомлений по брони | БД `notifications`, Kafka consumer group `notifications-v1` |

Обе БД работают на одном локальном сервере PostgreSQL. У сервисов отдельные роли и права доступа. Kafka — единственный канал передачи событий между сервисами.

```mermaid
flowchart LR
    Client --> Booking[Booking API]
    Client --> Notifications[Notifications API]
    Booking --> Cache[(Redis)]
    Booking --> DB1[(booking)]
    DB1 --> Relay[Outbox relay]
    Relay --> Kafka[Kafka]
    Kafka --> Notifications
    Notifications --> DB2[(notifications)]
```

## Запуск

Нужны Docker Engine и Docker Compose. Compose создаёт схемы и три тестовых стола при первом старте с пустым томом PostgreSQL.

```powershell
docker compose up --build -d
pwsh -File scripts/smoke.ps1
docker compose down
```

Если Docker Desktop на Windows выдаёт ошибку `x-docker-expose-session-sharedkey` для пути с кириллицей, запусти сборку из папки с ASCII-путём или выполни в PowerShell `$env:DOCKER_BUILDKIT = '0'` перед `docker compose up --build -d`.

Открой [веб-приложение](http://127.0.0.1:8080/). Список броней сохраняется в текущем браузере. Код позволяет открыть бронь в другом браузере. В интерфейсе время ресторана задано как UTC+3.

Smoke-тест ждёт запуска API и проверяет каталог, Redis, конкурентное создание брони, повтор запросов, смежные слоты, отмену и события из Kafka. Скрипт отменяет созданные брони. Записи и журнал остаются для просмотра. Для сборки вне Docker нужен .NET 10 SDK. Команда `dotnet build TableBooking.slnx`.

## API

| Метод | Путь | Результат |
| --- | --- | --- |
| GET | `/tables` | Столы и вместимость. `X-Cache` показывает `HIT` или `MISS` |
| GET | `/tables/availability?startsAt=…&endsAt=…&guests=…` | Свободные столы нужной вместимости |
| PUT | `/reservations/{id}` | Создание `201`, повтор с теми же данными `200`, пересечение или другой запрос с тем же ID `409` |
| GET | `/reservations/{id}` | Текущее состояние брони |
| POST | `/reservations/{id}/cancel` | Отмена или текущее состояние уже отменённой брони |
| GET | `/reservations/{id}/notifications` | Асинхронно пополняемый журнал событий в Notifications API |

OpenAPI JSON доступен на `http://127.0.0.1:8080/openapi/v1.json` и `http://127.0.0.1:8081/openapi/v1.json`. Каждый сервис также предоставляет `GET /health` с проверкой своей БД.

Клиент генерирует UUID брони. Тело `PUT` содержит `tableId`, `startsAt`, `endsAt` и `guests`. Время передаётся в ISO 8601 со смещением или `Z`. Слот начинается в будущем, длится от 1 минуты до 6 часов и задаётся с точностью до минуты. Конец слота не включён, поэтому стол можно занять сразу после предыдущей брони.

```powershell
$id = [guid]::NewGuid()
$start = [datetime]::UtcNow.Date.AddDays(1).AddHours(18)
$body = @{
    tableId = '10000000-0000-0000-0000-000000000002'
    startsAt = $start.ToString('o')
    endsAt = $start.AddHours(1).ToString('o')
    guests = 4
} | ConvertTo-Json

Invoke-RestMethod "http://127.0.0.1:8080/reservations/$id" -Method Put -ContentType application/json -Body $body
Invoke-RestMethod "http://127.0.0.1:8080/reservations/$id/cancel" -Method Post
Invoke-RestMethod "http://127.0.0.1:8081/reservations/$id/notifications"
```

## Согласованность

- PostgreSQL проверяет пересечения активных броней через GiST exclusion constraint. Поиск показывает актуальный снимок БД. Последнее решение о доступности принимает ограничение при записи.
- Redis кеширует каталог на 5 минут. Если операция с кешем завершилась ошибкой, Booking API читает каталог из PostgreSQL. Доступность всегда считается по БД.
- Изменение брони и запись в transactional outbox фиксируются одной транзакцией. Relay публикует событие в `reservation-events.v1` с ID брони как ключом. После подтверждения Kafka relay отмечает запись опубликованной.
- Если relay завершится между публикацией и записью отметки, Kafka может получить событие повторно. Notifications API дедуплицирует его по `event_id` и фиксирует offset после записи в свою БД.

Демо охватывает один ресторан, фиксированный каталог и журнал уведомлений. API без авторизации доступны на loopback. Уведомления видны через API журнала.

