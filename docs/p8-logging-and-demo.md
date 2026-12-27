# P8: журнал анализа и решения оператора (8.6)

Источник данных для раздела «Журнал и CI» итогового отчёта `teams/slopworks/p8.md`.
Реализация: `src/TeamSlopworks.Infrastructure/Diagnostics/JobEventLogger.cs`;
автотесты: `tests/TeamSlopworks.Api.Tests/JobAnalysisLoggingTests.cs`;
демонстрация из чистого клона: раздел «Анализ завершённого Job с mock-агентом и решение оператора (P8)» в `README.md`.

## Безопасный JSONL-фрагмент из прогона `JobAnalysisLoggingTests`

Событие анализа (`job.analysis`, `outcome: "created"`) и событие решения (`job.decision`)
с **другим** `correlation_id`, но теми же `job_id` и `suggestion_id`, `choice: "accept"`, `outcome: "decided"`:

```jsonl
{"level":"information","operation":"job.analysis","job_id":"f144f1f3-a822-4aab-8275-f530b6f6cf0d","suggestion_id":"318d1691-939d-4587-b278-d807c74675ff","correlation_id":"fc36f7c20ef7492fbfc6b90e24906a09","outcome":"created"}
{"level":"information","operation":"job.decision","job_id":"f144f1f3-a822-4aab-8275-f530b6f6cf0d","suggestion_id":"318d1691-939d-4587-b278-d807c74675ff","correlation_id":"1ea03bd11875409b8aab432efd64ccc0","choice":"accept","outcome":"decided"}
```

Отказ проверки ответа агента (`Warning`, `operation: "job.analysis"`, `outcome: "rejected"`,
`error_code: "agent_invalid_response"`, безопасная причина `reason`):

```jsonl
{"level":"warning","operation":"job.analysis","job_id":"3733c531-9f38-4118-b509-ddc1b3e1ac81","correlation_id":"efe4978fcfea4cb1b03fe78f70ad798e","outcome":"rejected","error_code":"agent_invalid_response","reason":"schema_validation_failed"}
```

`C_analysis = fc36f7c20ef7492fbfc6b90e24906a09`, `C_decision = 1ea03bd11875409b8aab432efd64ccc0`,
`C_reject = efe4978fcfea4cb1b03fe78f70ad798e` — три независимых correlation ID, сгенерированных
`CorrelationIdMiddleware` для каждого HTTP-запроса без заголовка `X-Correlation-Id`.

## Исключение секретов и содержимого документов

В обоих тестах в запросах передавались искусственный секрет
`P8_ARTIFICIAL_SECRET_7a6b5c4d3e2f` (заголовок `Authorization: Bearer ...`, а также внутри PDF)
и маркер содержимого пользовательского документа `CONFIDENTIAL_USER_DOCUMENT_BODY_P8_999`
(в байтах PDF и в ответе fake OCR).
`AssertNoLeaks` проверяет **все** собранные записи лога (сообщения, `State`, `Scopes`, исключения)
через сериализацию `CaptureProvider.Entries`: ни секрет, ни текст документа в журнале отсутствуют.
Все строковые поля журнала проходят через `LogRedactor.Sanitize`; в `reason` попадают только
фиксированные диагностические коды сервиса, а не сырой ответ агента или текст PDF.

## Команды проверки и результаты

Только тесты журнала (выводят безопасные JSONL-строки через `ITestOutputHelper`):

```bash
dotnet test tests/TeamSlopworks.Api.Tests/TeamSlopworks.Api.Tests.csproj \
  --filter FullyQualifiedName~JobAnalysisLoggingTests \
  --logger "console;verbosity=detailed"
# Всего тестов: 2, пройдено: 2
```

Полный регрессионный прогон (включая все тесты P1–P7) и проверка порогов покрытия:

```bash
dotnet build TeamSlopworks.slnx
rm -rf TestResults
dotnet test TeamSlopworks.slnx --no-build --settings coverlet.runsettings \
  --collect:"XPlat Code Coverage" --results-directory TestResults
python3 scripts/check-coverage.py --results-dir TestResults --min-total 80 --min-core 85
```

Результаты прогона: **380 тестов пройдено, 0 провалено, 0 пропущено**
(Domain 49, Application 163, Infrastructure 107, Api 61); 4 Cobertura-отчёта.

| Сборка | Covered | Valid | Line % | Порог |
| --- | ---: | ---: | ---: | --- |
| `TeamSlopworks.Api` | 208 | 217 | 95.9% | — |
| `TeamSlopworks.Application` | 613 | 638 | 96.1% | >= 85.0% |
| `TeamSlopworks.Domain` | 75 | 75 | 100.0% | >= 85.0% |
| `TeamSlopworks.Infrastructure` | 574 | 634 | 90.5% | — |
| **TOTAL** | **1470** | **1564** | **94.0%** | **>= 80.0%** |

`COVERAGE GATE PASSED`.
