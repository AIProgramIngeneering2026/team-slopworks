# Стратегия тестирования

Доли ниже задают целевое распределение сценариев. Сценарий полного цикла
относится к E2E, даже если его тест находится в проекте API.

| Уровень | Целевая доля | Что проверяем |
| --- | --- | --- |
| Модульные | ~65–70% | `TeamSlopworks.Domain.Tests` и `TeamSlopworks.Application.Tests`: `Job`, `ToolRegistry`, `ToolInvoker`, `Dispatcher`, `DocumentProcessingPlan`, `OcrTool`, `StatisticsTool`, `InMemoryJobRepository`. Быстрые проверки, обычно десятки миллисекунд, без сети, диска и БД. |
| Интеграционные | ~25–30% | `TeamSlopworks.Infrastructure.Tests`: временная SQLite, EF-миграции, транзакции и `LocalFileStorage`. `TeamSlopworks.Api.Tests`: `WebApplicationFactory<Program>`, реальная SQLite, валидация, ProblemDetails и контракт [OpenAPI](api/openapi.yaml). |
| Сквозные (E2E) | ~5–10% | `EndToEndAndRestartTests` и E2E-сценарии в `TeamSlopworks.Api.Tests`: асинхронный цикл `POST /jobs` → `JobProcessingWorker` → `GET /jobs/{id}`, успешный результат, отказ OCR, перезапуск сервиса и восстановление прерванных заданий в `Running`. |

## Изоляция зависимостей

| Зависимость | Модульные | Интеграционные и E2E |
| --- | --- | --- |
| `IOcrAdapter` | Stub/fake `TestOcrAdapter` и spy для подсчёта вызовов и повторов | Stub `FixedOcrAdapter` или управляемый адаптер для успешных и ошибочных ответов без обращения к внешнему OCR-серверу |
| `IJobRepository`, `IFileStorage` | Fake `InMemoryJobRepository` и `InMemoryFileStorage` | Реальная SQLite и `LocalFileStorage` во временном каталоге |
| `ITool` | Stub/spy при проверках `Dispatcher`, `ToolRegistry` и `ToolInvoker`: неизвестная операция, несовпадение типов, падение инструмента | Штатные инструменты приложения |

Тест создаёт свои экземпляры объектов. При работе с файлами или БД он создаёт
отдельный каталог через `Directory.CreateTempSubdirectory(...)` и удаляет его в
`finally` либо при освобождении фикстуры. Проверки не зависят от порядка запуска
или текущего времени. Конкурентные тесты синхронизируют старт и проверяют
инварианты при любом победителе.

## Обязательные регрессионные сценарии

| ID | Сценарий |
| --- | --- |
| CRIT-01 | `Created → Running → Done/Failed`, запрет недопустимых переходов и единственный победитель при конкурентных переходах `Job`. |
| CRIT-02 | Неизвестная операция в `ToolRegistry`, несовпадение типов и исключение инструмента в `ToolInvoker`, валидация параметров `OcrTool` и `StatisticsTool`. |
| CRIT-03 | Ровно один повтор при `ocr_timeout`, отсутствие повтора при прочих ошибках OCR, восстановление `Running → Failed (processing_interrupted)` после падения процесса. |
| CRIT-04 | `POST /jobs` и опрос `GET /jobs/{id}` по HTTP с SQLite: `done` с текстом и статистикой либо `failed` с ошибкой. Результат доступен после перезапуска сервиса. |
| CRIT-05 | Идемпотентность `POST /jobs` на SQLite: тот же ключ и тело → `200`, другое тело или язык → `409 idempotency_conflict`. Смена статуса и запись истории атомарны, EF-миграции применяются к пустой БД. |
| CRIT-06 | `application/problem+json` по RFC 9457, статусы `400`, `404`, `413`, `415`, `422`, `500`. В ответах отсутствуют трассировки, локальные пути и SQL. |

## Имена тестов и покрытие

Новые тесты именуем `test_<что>_<при_каких_условиях>_<ожидаемый_результат>`.
В каждом тесте выделяем `// Arrange`, `// Act`, `// Assert`.

Целевое покрытие строк составляет не менее **80%** по решению и не менее **85%**
для каждой сборки ядра (`TeamSlopworks.Domain`, `TeamSlopworks.Application`).
Сгенерированные файлы `Persistence/Migrations/*.cs` исключаются из расчёта.
Команду запуска покрытия см. в [README.md](../README.md), проверку порогов —
в [CI](../.github/workflows/ci.yml).
