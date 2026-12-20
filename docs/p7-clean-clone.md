# Проверка 7.5: воспроизводимый запуск из чистого клона

## Условия проверки

- Чистый клон ветки `feat/postgres-compose-and-diagnostic-hooks` во временную директорию `/tmp/slopworks-clean-clone-p7`.
- Файл `.env` отсутствует (`ls: .env: No such file or directory`), личные токены и секреты не используются.
- Стек (`api`, `postgres:17-alpine`, `fake-ocr`) поднимается одной документированной командой `docker compose up -d --build` (в проверке использован `-p slopworks-clean` для изоляции имени проекта).

## Выполненные команды

```bash
git clone --branch feat/postgres-compose-and-diagnostic-hooks <repo> /tmp/slopworks-clean-clone-p7
cd /tmp/slopworks-clean-clone-p7
ls -la .env || true

docker compose -p slopworks-clean up -d --build
docker compose -p slopworks-clean ps

curl -i -sS http://localhost:8080/health/live
curl -i -sS http://localhost:8080/health/ready

curl -sS -X POST http://localhost:8080/jobs \
  -H "Idempotency-Key: p7-clean-clone-001" \
  -F "file=@/tmp/clean-clone-smoke.pdf;type=application/pdf" \
  -F 'parameters={"language":"ru"}'

curl -sS http://localhost:8080/jobs/243eeb45-ba4c-41cb-b8af-a585272abb97

docker compose -p slopworks-clean down -v
rm -rf /tmp/slopworks-clean-clone-p7
```

## Реальные результаты

1. **Запуск контейнеров:**
   ```text
   NAME                         IMAGE                 COMMAND                  SERVICE    CREATED         STATUS                   PORTS
   slopworks-clean-api-1        slopworks-clean-api   "dotnet TeamSlopwork…"   api        6 seconds ago   Up Less than a second    0.0.0.0:8080->8080/tcp, [::]:8080->8080/tcp
   slopworks-clean-fake-ocr-1   python:3.12-alpine    "python /app/server.…"   fake-ocr   6 seconds ago   Up 5 seconds (healthy)
   slopworks-clean-postgres-1   postgres:17-alpine    "docker-entrypoint.s…"   postgres   6 seconds ago   Up 5 seconds (healthy)   5432/tcp
   ```

2. **Проверки готовности:**
   ```http
   HTTP/1.1 200 OK
   {"status":"live"}

   HTTP/1.1 200 OK
   {"status":"ready","database":"Database connection succeeded."}
   ```

3. **Сквозная обработка задания (API → PostgreSQL 17 → JobProcessingWorker → fake-ocr):**
   ```http
   HTTP/1.1 202 Accepted
   Location: /jobs/243eeb45-ba4c-41cb-b8af-a585272abb97
   Retry-After: 2

   {"id":"243eeb45-ba4c-41cb-b8af-a585272abb97","status":"created"}
   ```
   ```json
   {"id":"243eeb45-ba4c-41cb-b8af-a585272abb97","status":"done","result":{"text":"Recognized document text","wordCount":3,"characterCount":24}}
   ```

4. **Остановка и очистка:** `docker compose -p slopworks-clean down -v` остановил и удалил все контейнеры, сеть и volume за 0.2s.
