# P8: миграция, старый клиент и перезапуск

Проверка выполнена на одном SQLite-файле с Job `8c7d8397-47fa-4f09-9c86-32b46f9d8072`. До обновления использован исполняемый API `0.1.0` из коммита `5c15955` (P7). Первая версия применила миграции до `20261220153022_AddCreationCorrelationId`, P8 при старте применила `20261227154404_AddJobSuggestionsAndDecisions`. Job заранее сохранён как `Failed` с `FailureCode=ocr_timeout` и внутренним `FailureDetail`.

## Воспроизведение

Автотест поднимает базу на последней миграции P7, добавляет тот же Job, сравнивает тело ответа с зафиксированным ответом P7 и перезапускает API P8 на том же файле. Он также проверяет идемпотентный повтор, конфликт при смене комментария и два конкурирующих решения.

```bash
dotnet test tests/TeamSlopworks.Api.Tests \
  --filter FullyQualifiedName~JobAnalysisMigrationCompatibilityTests \
  --logger "console;verbosity=detailed"
```

Для проверки с обоими бинарниками из корня репозитория:

```bash
legacy_dir=$(mktemp -d)
git worktree add --detach "$legacy_dir/p7" 5c15955
dotnet build "$legacy_dir/p7/src/TeamSlopworks.Api/TeamSlopworks.Api.csproj"
dotnet build src/TeamSlopworks.Api/TeamSlopworks.Api.csproj

export ASPNETCORE_URLS=http://127.0.0.1:5088
export Storage__Provider=SQLite
export Storage__ConnectionString="Data Source=$legacy_dir/p8-check.db;Pooling=False"
export Storage__FilesDirectory="$legacy_dir/files"
export Worker__Enabled=false
dotnet "$legacy_dir/p7/src/TeamSlopworks.Api/bin/Debug/net10.0/TeamSlopworks.Api.dll"
```

В другом терминале, пока P7 запущен, подставьте значение `legacy_dir` и добавьте запись:

```bash
python3 - "$legacy_dir/p8-check.db" <<'PY'
import sqlite3
import sys

with sqlite3.connect(sys.argv[1]) as db:
    db.execute("""
        INSERT INTO Jobs (Id, Status, Language, FilePath, RequestHash, FailureCode,
                          FailureDetail, CreatedAtUtc, UpdatedAtUtc)
        VALUES ('8C7D8397-47FA-4F09-9C86-32B46F9D8072', 'Failed', 'ru', 'legacy.pdf',
                'legacy-hash', 'ocr_timeout', 'Private provider detail',
                '2026-12-27T00:00:00.0000000Z', '2026-12-27T00:00:00.0000000Z')
    """)
PY

job=http://127.0.0.1:5088/jobs/8c7d8397-47fa-4f09-9c86-32b46f9d8072
curl -sS "$job" -o "$legacy_dir/before.json"
```

Остановите P7 и в первом терминале запустите P8 командой `dotnet src/TeamSlopworks.Api/bin/Debug/net10.0/TeamSlopworks.Api.dll` с теми же переменными окружения. Во втором терминале:

```bash
curl -sS "$job" -o "$legacy_dir/after.json"
cmp "$legacy_dir/before.json" "$legacy_dir/after.json"
curl -si "$job/analysis"
curl -si "$job/suggestions/7b4e1194-2e21-4e61-a6e0-9f4e2a93b6f1/decision" \
  -H 'Content-Type: application/json' --data '{"choice":"accept","comment":"Сверю с журналом провайдера"}'
curl -sS -D - -X POST "$job/analysis" -o "$legacy_dir/pending.json"
id=$(python3 -c 'import json,sys; print(json.load(sys.stdin)["suggestionId"])' < "$legacy_dir/pending.json")
curl -sS -D - "$job/suggestions/$id/decision" \
  -H 'Content-Type: application/json' --data '{"choice":"accept","comment":"Сверю с журналом провайдера"}' \
  -o "$legacy_dir/decided.json"
```

Остановите P8 и снова запустите тот же бинарник. Сверьте тела:

```bash
curl -sS "$job/analysis" -o "$legacy_dir/restored.json"
curl -sS "$job" -o "$legacy_dir/restarted.json"
cmp "$legacy_dir/decided.json" "$legacy_dir/restored.json"
cmp "$legacy_dir/before.json" "$legacy_dir/restarted.json"
```

## Фактический результат

| Шаг | HTTP | Результат |
|---|---|---|
| 1. Чтение через `0.1.0` | `GET /jobs/{id}` → `200` | Старый ответ ниже. |
| 2. Обновление SQLite | Старый GET → `200`; GET анализа и POST решения → `404` | Старый ответ побайтово совпал; оба новых запроса вернули `suggestion_not_found`. |
| 3. Анализ и решение | POST анализа → `201`; POST решения → `200` | `Location: /jobs/8c7d8397-47fa-4f09-9c86-32b46f9d8072/analysis`; предложение и решение ниже. |
| 4. Новый процесс P8 | GET анализа → `200` | Ответ побайтово совпал с ответом на POST решения, включая `decidedAtUtc`. |
| 5. Повтор старого клиента | `GET /jobs/{id}` → `200` | Ответ побайтово совпал с шагом 1. |

Шаги 1, 2 и 5 — старый GET:

```json
{"id":"8c7d8397-47fa-4f09-9c86-32b46f9d8072","status":"failed","error":{"type":"about:blank","title":"Gateway Timeout","status":504,"detail":"OCR не ответил за две попытки.","instance":"/jobs/8c7d8397-47fa-4f09-9c86-32b46f9d8072","code":"ocr_timeout","errors":{}}}
```

Шаг 2 — GET анализа и преждевременный POST решения:

```json
{"type":"about:blank","title":"Not Found","status":404,"detail":"Для указанного задания предложение агента не найдено.","instance":"/jobs/8c7d8397-47fa-4f09-9c86-32b46f9d8072/analysis","code":"suggestion_not_found","errors":{}}
```

```json
{"type":"about:blank","title":"Not Found","status":404,"detail":"Для указанного задания предложение агента не найдено.","instance":"/jobs/8c7d8397-47fa-4f09-9c86-32b46f9d8072/suggestions/7b4e1194-2e21-4e61-a6e0-9f4e2a93b6f1/decision","code":"suggestion_not_found","errors":{}}
```

Шаг 3 — POST анализа (`suggestionId` и `awaiting_decision` из OpenAPI `0.2.0`):

```json
{"suggestionId":"2ba37873-0bdd-4407-95be-51a7b467b793","jobId":"8c7d8397-47fa-4f09-9c86-32b46f9d8072","attemptNumber":1,"status":"awaiting_decision","createdAtUtc":"2026-12-27T15:52:57.2428918+00:00","suggestion":{"action":"check_ocr_provider","reason":"Внешний OCR-сервис не ответил или недоступен. Перед повторной отправкой документа сверьте статус и журнал OCR-провайдера.","evidence":[{"field":"status","value":"failed"},{"field":"error_code","value":"ocr_timeout"}],"confidence":0.85},"decision":null}
```

Шаги 3 и 4 — POST решения и GET анализа после перезапуска:

```json
{"suggestionId":"2ba37873-0bdd-4407-95be-51a7b467b793","jobId":"8c7d8397-47fa-4f09-9c86-32b46f9d8072","attemptNumber":1,"status":"decided","createdAtUtc":"2026-12-27T15:52:57.2428918+00:00","suggestion":{"action":"check_ocr_provider","reason":"Внешний OCR-сервис не ответил или недоступен. Перед повторной отправкой документа сверьте статус и журнал OCR-провайдера.","evidence":[{"field":"status","value":"failed"},{"field":"error_code","value":"ocr_timeout"}],"confidence":0.85},"decision":{"suggestionId":"2ba37873-0bdd-4407-95be-51a7b467b793","jobId":"8c7d8397-47fa-4f09-9c86-32b46f9d8072","choice":"accept","comment":"Сверю с журналом провайдера","decidedAtUtc":"2026-12-27T15:52:57.4370398+00:00"}}
```
