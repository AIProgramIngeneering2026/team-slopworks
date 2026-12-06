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
- `Storage__ConnectionString` задаёт строку подключения SQLite. По умолчанию `Data Source=data/slopworks.db`.
- `Storage__FilesDirectory` задаёт каталог загруженных PDF. По умолчанию `data/files`.

## Сборка и тесты

Требуется .NET SDK 10 (см. `global.json`).

```bash
dotnet build TeamSlopworks.slnx
dotnet test TeamSlopworks.slnx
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
- автогенерируемые миграции EF Core (`Persistence/Migrations/*.cs`) и `obj/` исключены через [`coverlet.runsettings`](coverlet.runsettings).

Стратегия тестирования описана в [`docs/testing.md`](docs/testing.md).

## Запуск сервиса

```bash
dotnet run --project src/TeamSlopworks.Api
```

Приложение применяет миграции SQLite при старте и фоновым воркером обрабатывает
задания, созданные через `POST /jobs`. Воркер можно отключить настройкой
`Worker__Enabled=false` (например, в тестах, которые проверяют состояние `created`).

## Настройки

Настройки задаются в `appsettings.json` или переменными окружения с двойным
подчёркиванием вместо `:`.

| Переменная | Назначение | Значение по умолчанию |
| --- | --- | --- |
| `Storage__ConnectionString` | Подключение к SQLite | `Data Source=data/slopworks.db` |
| `Storage__FilesDirectory` | Каталог загруженных PDF | `data/files` |
| `Upload__MaxRequestBodyBytes` | Лимит тела multipart-запроса | `20971520` (20 МиБ) |
| `Worker__PollIntervalMs` | Пауза между опросами очереди | `100` |
| `Worker__Enabled` | Включение фоновой обработки | `true` |

## Стек

C#, .NET, ASP.NET Core, Entity Framework Core с миграциями, SQLite с переходом на PostgreSQL, xUnit.
