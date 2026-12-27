# План изменения P8: «Агент предлагает, оператор решает»

## 1. Выбранный Job и сценарий

В сервисе `team-slopworks` выбран основной `Job` — фоновая обработка одного PDF-документа (`POST /jobs` → `created → running → done | failed`). По [ADR-0003](adr/0003-no-job-cancellation.md) отмена и перезапуск `Job` через API не поддерживаются, поэтому у каждого `Job` ровно одна попытка выполнения (`attemptNumber = 1`).

Сценарий работы дежурного оператора:

1. После завершения `Job` (`status = done` или `status = failed`) оператор запрашивает совет по следующему шагу через `POST /jobs/{id}/analysis`.
2. Сервис формирует минимальный безопасный контекст (`JobAnalysisToolInput`) строго по allowlist полей, вызывает зарегистрированный инструмент `job_advisor` через `IToolRegistry`, валидирует ответ и сохраняет одно предложение на попытку `(job_id, attempt_number)` со статусом ожидания решения (`decision = null`).
3. Оператор просматривает предложенное действие (`action`), обоснование (`reason`), проверяемые факты (`evidence`) и уверенность (`confidence`), после чего фиксирует решение (`accept` или `reject`) с обязательным непустым комментарием через `POST /jobs/{id}/suggestions/{suggestionId}/decision`. Сервис сохраняет решение отдельно от предложения с серверным временем `decidedAtUtc`.
4. Следующая смена читает и предложение агента, и решение оператора через `GET /jobs/{id}/analysis`, в том числе после перезапуска приложения. Обычное чтение `GET /jobs/{id}` анализ не запускает и сохраняет формат версии `0.1.0`.

## 2. Закрытый перечень допустимых советов агента

Агент (`job_advisor`) может вернуть только одно из пяти фиксированных действий (`action`):

| `action` | Условие применения | Смысл для оператора |
|---|---|---|
| `accept_result` | `status = done` и `word_count > 0` | Результат OCR непустой, можно принимать и выдавать клиенту. |
| `manual_quality_check` | `status = done` и `word_count == 0` | Обработка завершилась успешно, но текст пустой — требуется ручная проверка скана. |
| `check_ocr_provider` | `status = failed` и `error_code ∈ {ocr_timeout, ocr_unavailable}` | Сбой внешнего OCR-сервиса — перед повторной отправкой документа нужно сверить статус и журнал OCR-провайдера. |
| `request_better_pdf` | `status = failed` и `error_code = unreadable_document` | PDF повреждён или зашифрован — нужно запросить корректный документ. |
| `escalate_pipeline_error` | `status = failed` и `error_code ∈ {ocr_invalid_response, processing_interrupted, processing_failed}` | Некорректный ответ OCR или внутренний сбой конвейера — передать на разбор команде. |

## 3. Границы данных и запрещённые действия агента

### Разрешённые поля входа (`JobAnalysisToolInput`, явный allowlist)

Агенту передаётся только структура `JobAnalysisToolInput`, собираемая в `JobAnalysisContextBuilder.Build(JobRecord)`:

- `job_id` — UUID задания;
- `attempt_number` — номер попытки выполнения (`1` для текущей модели);
- `status` — конечный статус задания (`done` или `failed`);
- `language` — язык OCR (`ru` или `en`);
- `word_count` — количество слов (только при `status = done`);
- `character_count` — количество символов (только при `status = done`);
- `error_code` — стабильный машинный код ошибки из `JobFailure.Code` (только при `status = failed`).

### Запрещённые поля (никогда не передаются агенту и не попадают в журнал)

- `ResultText` (распознанный текст пользовательского PDF-документа);
- `FilePath` (локальный путь хранения загруженного PDF);
- `IdempotencyKey` и `RequestHash`;
- `FailureDetail` (произвольный текст внутренней ошибки);
- HTTP-заголовки `Authorization`, токены, API-ключи и строки подключения к БД.

### Запрещённые действия агента

- Запись решения оператора или автоподтверждение предложения (даже при `confidence = 1.0` решение всегда принимает человек).
- Любое изменение состояния, результата или ошибки в таблице `Jobs`.
- Повторный запуск обработки `Job` или вызов внешнего `IOcrAdapter` / `OcrTool` / `Dispatcher`.
- Автоматический запуск анализа при обычном запросе `GET /jobs/{id}`.

## 4. Где код выполняет проверки

| Проверка | Компонент / файл | Поведение |
|---|---|---|
| Права доступа и привязка ресурса (действующая модель доступа v1 — capability UUID из `docs/api/openapi.yaml`) | `src/TeamSlopworks.Api/Endpoints/JobAnalysisEndpoints.cs` | Проверяет строгий формат UUID для `id` и `suggestionId` (`400 invalid_request`), существование `Job` (`404 job_not_found`), существование предложения и его принадлежность указанному `jobId` (`404 suggestion_not_found`). |
| Состояние `Job` | `src/TeamSlopworks.Application/Analysis/JobAnalysisService.cs` | До обращения к `IToolRegistry` проверяет, что `Job.Status` находится в конечном состоянии `Done` или `Failed`; для `Created`/`Running` возвращает `409 job_not_completed`, не вызывая агента. |
| Ответ `Tool` (`job_advisor`) | `src/TeamSlopworks.Application/Analysis/SuggestionResponseValidator.cs` | Выполняет строгий разбор JSON: запрещает любые лишние и служебные поля (`decision`, `operator_decision`, `auto_approve`, `status`, `job_status` и др.), проверяет принадлежность `action` закрытому списку, непустой `reason`, диапазон `0 <= confidence <= 1` (исключая `NaN`/`Infinity`) и непустой `evidence` со строгим совпадением каждого `{field, value}` с разрешёнными фактами `JobAnalysisToolInput`. |
| Хранение и идемпотентность решений | `src/TeamSlopworks.Infrastructure/Persistence/JobSuggestionRepository.cs` | Гарантирует одно сохранённое предложение на `(JobId, AttemptNumber)` и окончательность первого решения оператора (повтор с теми же `choice` и `comment` возвращает сохранённую запись, изменение даёт `409 decision_conflict`). |

## 5. Изменения API и БД

### HTTP API (`0.1.0 → 0.2.0`, `docs/api/openapi.yaml`)

- Новые операции (тег `Analysis`):
  - `POST /jobs/{id}/analysis` (`requestJobAnalysis`) — запрос анализа завершённого `Job` (`201` при создании нового предложения, `200` при возврате уже сохранённого для попытки, `400`, `404 job_not_found`, `409 job_not_completed`, `502 agent_invalid_response`, `503`, `504 agent_timeout`);
  - `GET /jobs/{id}/analysis` (`getJobAnalysis`) — чтение сохранённого предложения и решения оператора (`200`, `400`, `404 job_not_found / suggestion_not_found`, `503`);
  - `POST /jobs/{id}/suggestions/{suggestionId}/decision` (`submitOperatorDecision`) — запись окончательного решения оператора (`choice: accept | reject`, непустой `comment` 1..1000 символов; `200`, `400`, `404`, `409 decision_conflict`, `422 invalid_parameters`, `503`).
- Существующие операции `POST /jobs`, `GET /jobs/{id}`, `GET /health/live`, `GET /health/ready` и схемы `CreatedJob`, `RunningJob`, `DoneJob`, `FailedJob` **не изменяются** — обеспечивается полная обратная совместимость со старыми клиентами версии `0.1.0`.

### Схема БД (SQLite и PostgreSQL)

Таблица `Jobs` не изменяется. Добавляются две новые таблицы и соответствующие EF Core миграции для `AppDbContext` (SQLite) и `PostgresAppDbContext` (PostgreSQL):

- `JobSuggestions`: `Id` (PK), `JobId` (FK → `Jobs.Id`, `ON DELETE CASCADE`), `AttemptNumber`, `Action`, `Reason`, `EvidenceJson`, `Confidence`, `CreatedAtUtc`, `AnalysisCorrelationId`. Уникальный индекс `(JobId, AttemptNumber)`.
- `OperatorDecisions`: `SuggestionId` (PK, FK → `JobSuggestions.Id`, `ON DELETE CASCADE`), `JobId` (индекс), `Choice`, `Comment`, `DecidedAtUtc`, `DecisionCorrelationId`. Решение оператора хранится отдельно от предложения агента.

## 6. Риски, способы проверки и план отката

### Риски и меры защиты

| Риск | Мера защиты |
|---|---|
| Попытка агента подменить решение оператора или статус Job (prompt injection / лишние поля JSON) | Строгий allowlist входа (текст PDF не передаётся агенту) и строгий `SuggestionResponseValidator`, отклоняющий любые неожиданные свойства (`decision`, `operator_decision`, `auto_approve`, `status`, `job_status` и т.д.) с `502 agent_invalid_response` без сохранения. |
| Гонка двух одновременных запросов `POST /jobs/{id}/analysis` | Уникальный индекс `(JobId, AttemptNumber)` + транзакционная операция `SaveOrGetSuggestionAsync`: оба клиента получают один и тот же `suggestionId` и одинаковое содержание. |
| Гонка двух операторов с противоположными решениями | Первичный ключ `OperatorDecisions.SuggestionId`: сохраняется первое решение, второй клиент получает `409 decision_conflict`, чтение возвращает победившее решение. |
| Потеря сетевого ответа на `POST .../decision` и повтор запроса | Идемпотентный повтор: при совпадении `choice` и `comment` возвращается `200` с исходным решением и исходным серверным временем `decidedAtUtc`. |
| Повторный вызов OCR или изменение `Jobs` при анализе/решении | `JobAnalysisService` и `JobSuggestionRepository` не имеют зависимостей на `IOcrAdapter`/`Dispatcher` и выполняют только чтение `Jobs`; покрывается проверкой счётчика вызовов OCR и неизменности `GET /jobs/{id}`. |
| Утечка секретов или текста документа в структурированный журнал | В `JobEventLogger` пишутся только `operation`, `job_id`, `suggestion_id`, `correlation_id`, `choice`, `outcome`, `error_code`, `reason` через `LogRedactor.Sanitize`; содержимое PDF и комментарии/секреты не логируются. |
| Поломка старых клиентов при обновлении БД с версии `0.1.0` | Аддитивная миграция (только новые таблицы), неизменный контракт `GET /jobs/{id}`, проверка сценария миграции и перезапуска на Job версии `0.1.0`. |

### Способы проверки

- Unit-тесты доменных моделей, `JobAnalysisContextBuilder` (проверка allowlist и отсутствия запрещённых полей), `SuggestionResponseValidator` (все отказы и валидные случаи), `MockJobAdvisorTool` и `JobAnalysisService`.
- Интеграционные тесты миграций SQLite/PostgreSQL, сценария обновления со старым Job версии `0.1.0` и перезапуска приложения.
- Конкурентные и отказоустойчивые API-тесты: два одновременных анализа, потеря ответа при записи решения, два противоположных решения, таймаут/невалидный ответ и восстановление, попытка автоподтверждения, неизменность `Job` и счётчика OCR.
- Структурированное логирование (два разных `correlation_id`, общие `job_id` и `suggestion_id`, запись отказа проверки и причины) и полный прогон CI (`dotnet build`, `dotnet test`, coverage gate `TOTAL >= 80%`, `Domain >= 85%`, `Application >= 85%`).

### План отката

1. На уровне приложения: отключить регистрацию маршрутов `app.MapJobAnalysisEndpoints()` в `Program.cs` (или откатить коммиты реализации) — старые маршруты `/jobs`, `/jobs/{id}`, `/health/live`, `/health/ready` продолжат работать без изменений.
2. На уровне БД: применить метод `Down()` EF Core миграции (`AddJobSuggestionsAndDecisions` / `AddJobSuggestionsAndDecisionsPostgres`), который удаляет только таблицы `OperatorDecisions` и `JobSuggestions` и не затрагивает таблицу `Jobs`, `IdempotencyRecords`, `JobStatusHistory` и данные клиентов версии `0.1.0`.
