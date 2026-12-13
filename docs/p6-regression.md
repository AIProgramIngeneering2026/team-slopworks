# Практика 6. Контракт ответа и регрессия OCR

## 6.2. Контракт HTTP-ответа

Для успешного `POST /v1/ocr/recognize` ожидаются `200 OK`, media type
`application/json` и `X-Ocr-Contract-Version: 1`. Параметры media type,
например `charset=utf-8`, допускаются.

| HTTP-ответ | Код ошибки Job |
|---|---|
| `408` или `504` | `ocr_timeout` |
| `422` | `unreadable_document` |
| Остальные `5xx` | `ocr_unavailable` |
| Остальные статусы, кроме `200`, или нарушение требований к заголовкам при `200` | `ocr_invalid_response` |

Тесты в [OcrContractAndContentTests.cs](../tests/TeamSlopworks.Infrastructure.Tests/OcrContractAndContentTests.cs)
прогоняют ответ fake-сервера через HTTP-адаптер и Dispatcher. Даже с
читаемым JSON задание завершается в `Failed`, если вместо
`application/json` получен `text/plain` либо версия контракта отсутствует
или равна `2`.

## 6.3. Содержимое ответа

```gherkin
Feature: Проверка содержимого ответа внешнего OCR

  Scenario: OCR сообщает об ошибке внутри HTTP 200
    Given на распознавание отправлен PDF с языком "ru"
    And FakeOcrServer отвечает на POST /v1/ocr/recognize статусом 200 OK
    And ответ содержит Content-Type "application/json; charset=utf-8"
    And ответ содержит X-Ocr-Contract-Version "1"
    And тело ответа OCR равно
      """
      {"status":"error","language":"ru","text":"OCR engine failed on page 1","pageCount":0}
      """
    When Dispatcher выполняет DocumentProcessingPlan
    Then статус задания равен Failed
    And код ошибки задания равен "ocr_invalid_response"
    And результат задания отсутствует
```

### Прогоны регрессии

До исправления новый тест запускался с валидатором из
[`4ced0e6`](https://github.com/AIProgramIngeneering2026/team-slopworks/commit/4ced0e64664d1524098a91af1dad0b2d3398f4b8).
После исправления использовались тот же тест и та же команда.

| Прогон | Команда | Фрагмент вывода |
|---|---|---|
| До исправления | `dotnet test tests/TeamSlopworks.Infrastructure.Tests --filter "FullyQualifiedName~Regression_ValidHeadersWithErrorStatusInBody_FailsJob"` | `Assert.Equal() Failure: Values differ`<br>`Expected: Failed`<br>`Actual:   Done`<br>`Failed!  - Failed:     1, Passed:     0, Skipped:     0, Total:     1` |
| После исправления | `dotnet test tests/TeamSlopworks.Infrastructure.Tests --filter "FullyQualifiedName~Regression_ValidHeadersWithErrorStatusInBody_FailsJob"` | `Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1` |
