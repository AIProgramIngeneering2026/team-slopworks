# Конвейер обработки документов

Сервис для пользователей, которым нужно получить текст из сканированного PDF через API. Пользователь отправляет документ, получает идентификатор задания и по нему запрашивает состояние, извлечённый текст или причину ошибки.

## Возможности

- Распознавание сканированных PDF через внешний OCR-сервис и сохранение извлечённого текста.
- Повтор запроса с тем же файлом, параметрами и ключом идемпотентности возвращает прежнее задание, включая одновременные запросы.
- Если ключ уже использован с другим файлом или параметрами, сервис возвращает ошибку конфликта `409`. Новое задание не создаётся, прежнее не изменяется.
- Проверка содержимого файла до создания задания. ZIP-архив, в том числе переименованный в PDF, отклоняется без обращения к OCR.
- Один повтор обращения к OCR при тайм-ауте. После двух тайм-аутов задание переходит в состояние «отклонён», сохраняется причина ошибки.

Исходные PDF хранятся в локальной файловой системе. Задания, пути к файлам и результаты обработки хранятся в БД.

## Ограничения

Проверка полноты распознавания по страницам не входит в первую версию. Результат распознавания возвращается обычным текстом. Сохранение оформления, выделение разделов и преобразование в Markdown не гарантируются.

## Контракт API (P2)

Спецификация: [`docs/api/openapi.yaml`](docs/api/openapi.yaml) (OpenAPI 3.0.3).
Описаны `POST /jobs`, `GET /jobs/{id}`, ответы и ошибки ProblemDetails,
ключ идемпотентности и представления всех четырёх состояний Job.

## Настройки загрузки и хранения

- `Upload__MaxRequestBodyBytes` — лимит всего тела multipart-запроса в байтах. По умолчанию 20 МиБ (20971520 байт).
- `Upload__PollingIntervalSeconds` — интервал опроса в секундах. По умолчанию 2.
- `Storage__Provider` задаёт провайдер БД (`Sqlite` или `Postgres`). По умолчанию `Sqlite` (в Docker Compose задаётся `Postgres`).
- `Storage__ConnectionString` задаёт строку подключения к БД (SQLite или PostgreSQL). По умолчанию `Data Source=data/slopworks.db`.
- `Storage__FilesDirectory` задаёт каталог загруженных PDF. По умолчанию `data/files`.

## Сборка и тесты

Требуется .NET SDK 10 (см. `global.json`).

Запуск всех тестов (включая интеграционные и контрактные тесты внешней OCR-интеграции против встроенного fake-сервера без учётных данных внешнего сервиса) выполняется одной командой:

```bash
dotnet test TeamSlopworks.slnx
```

Сборка без запуска тестов:

```bash
dotnet build TeamSlopworks.slnx
```

### Покрытие кода

Запуск тестов со сбором Cobertura-отчётов и проверкой порогов покрытия (требуется Python 3):

```bash
rm -rf TestResults
dotnet test TeamSlopworks.slnx --settings coverlet.runsettings --collect:"XPlat Code Coverage" --results-directory TestResults
python3 scripts/check-coverage.py --results-dir TestResults --min-total 80 --min-core 85
```

Пороги покрытия (проверяются в CI):
- общий line coverage — не ниже **80%**;
- критические сборки ядра (`TeamSlopworks.Domain`, `TeamSlopworks.Application`) — не ниже **85%**;
- проверка полноты отчётов — в `TestResults` должно быть не меньше 4 Cobertura-отчётов и присутствовать все 4 рабочие сборки (`Api`, `Application`, `Domain`, `Infrastructure`);
- автогенерируемые миграции EF Core (`Persistence/Migrations/**/*.cs`) и `obj/` исключены через [`coverlet.runsettings`](coverlet.runsettings).

Стратегия тестирования описана в [`docs/testing.md`](docs/testing.md).

## Запуск через Docker Compose (из чистого клона)

Для воспроизводимого запуска приложения с PostgreSQL 17 и встроенным тестовым OCR-сервисом (`fake-ocr`) без личных токенов и секретов достаточно одной команды из корня репозитория:

```bash
docker compose up -d --build
```

Конфигурация по умолчанию задана в [`docker-compose.yml`](docker-compose.yml), а пример переменных окружения без секретов — в [`.env.example`](.env.example). При необходимости локального переопределения можно скопировать `.env.example` в `.env` (файл `.env` добавлен в `.gitignore`):

- `API_PORT` — локальный порт HTTP API (по умолчанию `8080`);
- `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD` — параметры локальной БД PostgreSQL в Compose (безопасные локальные значения по умолчанию без секретов продакшена);
- `Storage__Provider` — в Compose задаётся `Postgres` (миграции PostgreSQL применяются автоматически при старте API);
- `FAKE_OCR_MODE`, `FAKE_OCR_DELAY_SEC` — режим работы тестового OCR-сервиса (`ok`, `timeout`, `error`, `delay`).

Проверка готовности сервиса (liveness и readiness):

```bash
curl -fsS http://localhost:8080/health/live
curl -fsS http://localhost:8080/health/ready
```

Запуск автотестов:

```bash
dotnet test TeamSlopworks.slnx
```

Остановка сервисов (и полная очистка локальных volume при необходимости):

```bash
docker compose down
# или с удалением данных БД и файлов:
docker compose down -v
```

### Перенос данных из SQLite в PostgreSQL

Для переноса существующих записей (`Jobs`, `IdempotencyRecords`, `JobStatusHistory`) из SQLite в PostgreSQL используется скрипт [`scripts/migrate_sqlite_to_postgres.py`](scripts/migrate_sqlite_to_postgres.py):

```bash
python3 scripts/migrate_sqlite_to_postgres.py --sqlite data/slopworks.db \
  | docker compose exec -T postgres psql -U slopworks -d slopworks -v ON_ERROR_STOP=1
```

## Запуск сервиса локально (без Docker)

```bash
dotnet run --project src/TeamSlopworks.Api
```

Приложение применяет миграции БД при старте (SQLite по умолчанию или PostgreSQL при `Storage__Provider=Postgres`) и фоновым воркером обрабатывает
задания, созданные через `POST /jobs`. Воркер можно отключить настройкой
`Worker__Enabled=false` (например, в тестах, которые проверяют состояние `created`).

## Настройки

Настройки задаются в `appsettings.json` или переменными окружения с двойным
подчёркиванием вместо `:`.

| Переменная | Назначение | Значение по умолчанию |
| --- | --- | --- |
| `Storage__Provider` | Провайдер БД (`Sqlite` или `Postgres`) | `Sqlite` |
| `Storage__ConnectionString` | Подключение к БД (SQLite или PostgreSQL) | `Data Source=data/slopworks.db` |
| `Storage__FilesDirectory` | Каталог загруженных PDF | `data/files` |
| `Upload__MaxRequestBodyBytes` | Лимит тела multipart-запроса | `20971520` (20 МиБ) |
| `Worker__PollIntervalMs` | Пауза между опросами очереди | `100` |
| `Worker__Enabled` | Включение фоновой обработки | `true` |
| `Ocr__BaseUrl` | Базовый URL внешнего HTTP OCR-сервиса (`POST /v1/ocr/recognize`); если пусто — используется встроенный `SimplePdfOcrAdapter` | `""` |
| `Ocr__AttemptTimeoutMs` | Таймаут одной попытки обращения к OCR (мс) | `5000` |
| `Ocr__TotalTimeoutMs` | Общий лимит ожидания OCR с учётом повторов (мс) | `12000` |
| `Ocr__MaxRetries` | Максимальное число повторов OCR при `ocr_timeout` | `1` |
| `Ocr__RetryDelayMs` | Пауза перед повтором OCR (мс) | `0` |

## Стек

C#, .NET 10, ASP.NET Core, Entity Framework Core с миграциями, PostgreSQL 17 (и SQLite для локальных тестов), Docker Compose, xUnit.
