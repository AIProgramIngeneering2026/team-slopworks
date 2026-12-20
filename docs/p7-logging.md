# P7: структурированные события Job и correlation ID

## Как читать журнал

JSON-логер пишет время UTC (`Timestamp`) и уровень (`LogLevel`). Именованные
поля находятся в `State`:

| Поле | Значение |
|---|---|
| `operation` | `http.request`, `job.create`, `job.get`, `job.start`, `ocr.recognize`, `job.complete` или `job.fail`. |
| `job_id` | Идентификатор Job, общий для создания, выполнения и чтения. |
| `correlation_id` | Идентификатор текущего HTTP-запроса или идентификатор запроса создания для фоновых событий. |
| `creation_correlation_id` | Идентификатор запроса создания, сохранённый вместе с Job и используемый в фоне. У старых Job значение может быть пустым. |
| `outcome`, `error_code` | Исход операции и, если применимо, машинный код ошибки. Отказ `job.fail` имеет уровень `Warning`. |
| `language`, `word_count`, `character_count` | Язык и числовые метрики. Текст результата в событие не входит. |
| `http_method`, `http_path`, `http_status` | Метод, шаблон маршрута и статус ответа; в `ocr.recognize` `http_status` означает статус ответа OCR. |

API возвращает `X-Correlation-Id` в ответе. Если клиент не прислал один
допустимый идентификатор, API генерирует случайный. Передавайте в заголовке
только идентификатор трассировки. Строки авторизации, cookies, ключи API,
query-строка, содержимое PDF, распознанный текст и произвольная детализация
ошибок OCR в диагностические события не записываются.

Фоновое выполнение наследует связь с `POST /jobs` даже после завершения
HTTP-запроса; последующий `GET /jobs/{id}` имеет свой correlation ID. Для
поиска всей истории одной Job объединяйте события по `job_id`. Внутри
`CorrelationContext` вложенный `null` для correlation ID очищает его
(важно для старых Job), а `null` для Job ID наследует внешнее значение.
Выход из вложенной области восстанавливает оба внешних значения.

## Наблюдаемый пример

Локальный прогон с SQLite и `fake-ocr`: загрузка синтетического PDF вернула
`202 Accepted`, итоговый GET — `200 OK` и `done`. Ниже выбранные поля реальных
JSON-записей; `timestamp` и `level` извлечены из обёртки JSON-логера.

```jsonl
{"timestamp":"2026-12-20T15:54:21.412Z","level":"Information","operation":"job.create","job_id":"ba878374-2059-4be7-b181-6c9cf480f59c","correlation_id":"3e368028673946d2b53fd7fd9550bbb5","language":"ru","outcome":"created"}
{"timestamp":"2026-12-20T15:54:21.502Z","level":"Information","operation":"job.start","job_id":"ba878374-2059-4be7-b181-6c9cf480f59c","correlation_id":"3e368028673946d2b53fd7fd9550bbb5","creation_correlation_id":"3e368028673946d2b53fd7fd9550bbb5","language":"ru","outcome":"started"}
{"timestamp":"2026-12-20T15:54:21.558Z","level":"Information","operation":"ocr.recognize","job_id":"ba878374-2059-4be7-b181-6c9cf480f59c","correlation_id":"3e368028673946d2b53fd7fd9550bbb5","creation_correlation_id":"3e368028673946d2b53fd7fd9550bbb5","outcome":"succeeded","error_code":null,"http_status":200}
{"timestamp":"2026-12-20T15:54:21.572Z","level":"Information","operation":"job.complete","job_id":"ba878374-2059-4be7-b181-6c9cf480f59c","correlation_id":"3e368028673946d2b53fd7fd9550bbb5","creation_correlation_id":"3e368028673946d2b53fd7fd9550bbb5","outcome":"done","word_count":3,"character_count":24}
{"timestamp":"2026-12-20T15:54:21.647Z","level":"Information","operation":"job.get","job_id":"ba878374-2059-4be7-b181-6c9cf480f59c","correlation_id":"41f37d999c524a3c8d10ca0228d787a2","outcome":"done"}
```

## Проверки 7.1 и 7.2

```bash
dotnet test tests/TeamSlopworks.Api.Tests --filter "FullyQualifiedName~JobLoggingAndCorrelationTests"
```

Фрагмент вывода локального прогона:

```text
Пройден TeamSlopworks.Api.Tests.JobLoggingAndCorrelationTests.JobEvents_LinkCreateWorkerAndGetWithoutLoggingSecrets(ocrStatus: 500, outcome: "failed", errorCode: "ocr_unavailable")
Пройден TeamSlopworks.Api.Tests.JobLoggingAndCorrelationTests.JobEvents_LinkCreateWorkerAndGetWithoutLoggingSecrets(ocrStatus: 200, outcome: "done", errorCode: null)
Пройден TeamSlopworks.Api.Tests.JobLoggingAndCorrelationTests.JobEvents_LinkCreateWorkerAndGetWithoutLoggingSecrets(ocrStatus: 422, outcome: "failed", errorCode: "unreadable_document")
Тестовый запуск выполнен.
Всего тестов: 8
     Пройдено: 8
```

Во всех трёх сценариях проверены структурированные события и отсутствие
искусственного секрета и содержимого PDF в сообщениях, полях и областях
логирования (`Scopes`). Полный запуск: 315 тестов, четыре отчёта Cobertura,
`TOTAL 93.5%`, `Domain 100.0%`, `Application 97.9%`; пороги CI пройдены.
