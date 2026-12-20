# P7: проверка состояния сервиса (liveness / readiness)

## Правила проверок

- `GET /health/live` (liveness): проверяет только, что процесс приложения жив и обрабатывает HTTP-запросы. Проверка **не** обращается к базе данных и внешнему OCR. Всегда возвращает `200 OK`, `Cache-Control: no-store`, JSON со статусом `live` и проверкой `process=ok`.
- `GET /health/ready` (readiness): проверяет обязательную зависимость сервиса — доступность базы данных, где хранится очередь заданий и их состояние. При доступной БД возвращает `200 OK` (`status: ready`, `checks.database.status: ok`). При недоступной БД возвращает `503 Service Unavailable` (`status: not_ready`, `checks.database.status: unavailable`), `Cache-Control: no-store`.
- Внешний OCR **не** является обязательной зависимостью для приёма `POST /jobs`: задания принимаются в очередь БД и обрабатываются асинхронно с retry, поэтому OCR не блокирует readiness. Readiness зависит от обязательной БД.
- При остановке БД liveness остаётся `200`, а readiness становится `503`. После восстановления БД readiness должен снова вернуть `200` **без перезапуска приложения** (проверка выполняется на каждый запрос; при ошибке соединения проба сбрасывает сломанное состояние пула Npgsql и возвращает неготовность без утечки секретов).

## Автотесты (локально, без Docker)

Выполнены автотесты (см. вывод `dotnet test` / `check-coverage.py` в PR):

- `tests/TeamSlopworks.Infrastructure.Tests/DatabaseReadinessProbeTests.cs`
  - доступная БД (SQLite во временном файле) → `IsReady == true`, detail `Database is reachable.`
  - недоступная БД (некорректный путь/недоступное соединение) → `IsReady == false`, detail `Database connection check failed.`; в `Detail` нет строки подключения/секретов.
  - внешняя отмена `CancellationToken` → пробрасывается `OperationCanceledException`.
- `tests/TeamSlopworks.Api.Tests/HealthEndpointsTests.cs` (`WebApplicationFactory<Program>`)
  - доступная БД → `/health/live` = `200` (`status: "live"`), `/health/ready` = `200` (`status: "ready"`), `Cache-Control: no-store`.
  - цикл без перезапуска `WebApplicationFactory` с переключаемым тестовым `IDatabaseReadinessProbe`:
    1. БД доступна → `/health/ready` = `200`, `/health/live` = `200`.
    2. БД недоступна → `/health/ready` = `503` (`status: "not_ready"`), `/health/live` остаётся `200` (`status: "live"`).
    3. БД снова доступна (тот же экземпляр приложения) → `/health/ready` снова `200` (`status: "ready"`).

## Живая проверка с PostgreSQL (docker compose)

`PENDING_DOCKER_VERIFICATION_ON_MAIN`

Docker недоступен в локальном окружении агента (`docker info` не смог подключиться к Docker engine), поэтому реальный прогон с `postgres` контейнером здесь не выполнялся и выводы Docker **не выдумываются**. Ниже — точные команды для проверки на машине с Docker (как требуется заданием); прогон на `main` может выполнить `@txssu` при сборке финального отчёта.

### Команды (3 шага)

```bash
# Запуск стека
docker compose up -d --build

# Зафиксировать время старта API (доказательство, что приложение НЕ перезапускалось)
docker inspect -f '{{.State.StartedAt}} (restarts={{.RestartCount}})' $(docker compose ps -q api)

# Шаг 1: БД доступна
curl -i http://localhost:8080/health/live
curl -i http://localhost:8080/health/ready

# Шаг 2: остановка БД
docker compose stop postgres
curl -i http://localhost:8080/health/ready
curl -i http://localhost:8080/health/live

# Шаг 3: восстановление БД без перезапуска приложения
docker compose start postgres
# дождаться готовности postgres (2-3 сек / pg_isready)
docker compose exec postgres pg_isready -U slopworks -d slopworks
curl -i http://localhost:8080/health/ready

# Убедиться, что API не перезапускался
docker inspect -f '{{.State.StartedAt}} (restarts={{.RestartCount}})' $(docker compose ps -q api)

# Остановка
docker compose down
```

### Ожидаемый результат (критерии приёмки)

- Шаг 1: `/health/live` → `200`, `/health/ready` → `200`.
- Шаг 2: `/health/ready` → `503`, `/health/live` → `200` (процесс жив при недоступной БД).
- Шаг 3: `/health/ready` → снова `200`; `StartedAt` и `RestartCount=0` у контейнера `api` не изменились (приложение не перезапускалось).
