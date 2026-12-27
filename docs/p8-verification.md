# Практика 8.5. Протокол проверки

Мажирин А. А. (@Kexogg), команда slopworks. Прогон выполнен 27 декабря 2026 года.

```bash
dotnet test tests/TeamSlopworks.Api.Tests --filter "FullyQualifiedName~JobAnalysisConcurrencyAndFailureTests"
```

Прошли все 14 тестовых случаев. Для независимых сценариев создаётся отдельный Job через HTTP. Приложение запускается через `WebApplicationFactory<Program>` с временной SQLite, `FakeOcrServer` и подменённым `IJobAdvisorResponder`. Для неуспешного OCR сервер возвращает HTTP 504, который приложение сохраняет как `ocr_timeout`.

## Проверки

Все методы находятся в [JobAnalysisConcurrencyAndFailureTests.cs](../tests/TeamSlopworks.Api.Tests/JobAnalysisConcurrencyAndFailureTests.cs).

| Сценарий | Метод теста | Фактический результат |
|---|---|---|
| Успех и ошибка Job, принятие и отклонение совета | `Analysis_DoneAndFailedJobs_AcceptAndRejectIndependently` | Для `done` получен совет `accept_result` с непустым evidence, принят оператором. Для `failed` получен `check_ocr_provider` с фактом `error_code=ocr_timeout`, отклонён оператором. На отдельном Job с `confidence=1.0` ответ содержит `awaiting_decision` и `decision: null`. |
| Выполняющийся Job и неизвестный ID | `Analysis_RunningJobOrUnknownId_FailsBeforeCallingAgent` | Для `created` получен 409 `job_not_completed`, для неизвестного ID получен 404 `job_not_found`. Обычное чтение завершённого Job и попытка записать решение до предложения (404 `suggestion_not_found`) также оставили счётчик агента равным нулю. |
| Два одновременных запроса анализа одной попытки | `Analysis_TwoConcurrentRequests_ReturnSameSuggestionIdAndPayload` | Получены 201 и 200 с побайтно одинаковым JSON, включая ID, время создания и содержимое предложения. GET вернул тот же JSON, агент вызван один раз. |
| Повтор решения после потери ответа | `Decision_LostResponseRetry_ReturnsOriginalDecisionAndTimestamp` | Первый клиент получил `IOException`. GET подтвердил запись. Повтор вернул 200 с сохранёнными выбором, комментарием и `decidedAtUtc`. |
| Одновременные противоположные решения | `Decision_TwoConcurrentOppositeDecisions_OneWinsOtherGetsConflict` | Один из двух запросов получил 200, другой 409 `decision_conflict`. GET вернул решение и комментарий победителя. На другом Job изменение комментария при том же выборе также вернуло 409 и сохранило прежнее решение. |
| Таймаут, запрещённое действие, неверный факт, уверенность выше 1 и восстановление | `Analysis_FailureModes_RejectWithoutSavingAndRecoverAfterFix` | В четырёх случаях получены 504 `agent_timeout` или 502 `agent_invalid_response`. GET анализа вернул 404, JSON исходного Job совпал побайтно. После исправления mock повтор вернул 201, а GET прочитал сохранённое предложение. |
| Попытка автоматического подтверждения в ответе mock | `Analysis_PromptInjectionAndAutoApproveAttempt_Rejected` | Фраза из PDF и ответа OCR отсутствовала во входе агента. Каждое из полей `decision`, `auto_approve`, `job_status` вызвало 502 `agent_invalid_response`. GET анализа вернул 404 для каждого Job. |
| Сохранность исхода Job и число внешних вызовов до и после | `AnalysisAndDecision_DoNotMutateJobOutcomeOrCallOcrAgain` | На отдельных Job со статусами `done` и `failed` исходный JSON полностью совпал с ответом после анализа и решения. Счётчик запросов FakeOcrServer сохранил прежнее значение. |

В конкурентных сценариях оба запроса ожидают общий стартовый барьер `TaskCompletionSource`. Тест одновременно освобождает их и собирает ответы через `Task.WhenAll`. Для анализа mock задерживает ответ на 150 мс, чтобы у второго запроса было время дойти до сервиса, пока первый ожидает агента.

Потерю ответа имитирует клиентский `DelegatingHandler`. Он получает подтверждение HTTP 200 после записи решения, уничтожает ответ и выбрасывает `IOException` до передачи ответа вызывающему коду. Тест считывает решение отдельным GET, ждёт 50 мс и отправляет тот же POST с теми же выбором и комментарием. Время `decidedAtUtc` сравнивается с сохранённым значением.

Опубликованный контракт OpenAPI использует `awaiting_decision` для предложения, ожидающего оператора.

## Регрессия и покрытие

```bash
dotnet build TeamSlopworks.slnx
rm -rf TestResults
dotnet test TeamSlopworks.slnx --no-build --settings coverlet.runsettings --collect:"XPlat Code Coverage" --results-directory TestResults
python3 scripts/check-coverage.py --results-dir TestResults --min-total 80 --min-core 85
```

Сборка прошла без ошибок и предупреждений. Прошли все 394 теста решения и сформированы четыре отчёта Cobertura. Покрытие строк составило 94,1% суммарно, 100% для Domain и 96,1% для Application.
