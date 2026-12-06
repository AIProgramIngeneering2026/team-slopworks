# Что предложил ИИ

## Промпт

> Прочитай реальный код ядра в src/TeamSlopworks.Domain/Job.cs, src/TeamSlopworks.Application/Processing/Dispatcher.cs, DocumentProcessingPlan.cs, ToolRegistry.cs, ToolInvoker.cs, OcrTool.cs, StatisticsTool.cs, InMemoryJobRepository.cs и существующие тесты.
>
> Зафиксируй в docs/ai-edge-cases.md:
> Промпт, который давался модели (переданы классы ядра и список покрытых сценариев с просьбой найти пропущенные крайние случаи: повторы, гонки, граничные значения, отказ внешнего сервиса).
> Таблицу находок (6–8 конкретных пунктов): № | Категория | Находка | Решение (добавлен тест / отклонено) | Ссылка на тест или обоснование.

Модель сверила исходники со следующими уже покрытыми сценариями: обычные и
запрещённые переходы `Job`, конкурентный `Start`, один повтор OCR и исчерпание
попыток с подставным `ITool`, ошибка OCR без повтора на уровне инструмента,
отмена произвольного плана, пустой текст, обычные пробелы и суррогатная пара
внутри слова. Ниже зафиксированы уточнения к предложенным сценариям после
чтения кода и тестов.

## Находки

| № | Категория | Находка | Решение | Тест или обоснование |
| --- | --- | --- | --- | --- |
| 1 | Гонка | `Complete` и `Fail` спорят за один `Running` Job. Победитель определяет весь снимок состояния, проигравший получает `InvalidJobTransitionException`. | Добавлен тест | [JobEdgeCaseTests.cs](../tests/TeamSlopworks.Domain.Tests/JobEdgeCaseTests.cs), `test_job_when_concurrent_complete_and_fail_race_exactly_one_wins`. |
| 2 | Граничные значения | `Rehydrate(null)` отклоняется. Пробельные код или описание ошибки отклоняются с именем соответствующего параметра, снимок `Running` сохраняется. | Добавлены тесты | [JobEdgeCaseTests.cs](../tests/TeamSlopworks.Domain.Tests/JobEdgeCaseTests.cs), `test_job_rehydrate_when_state_is_null_throws_argument_null` и `test_job_fail_when_code_or_detail_whitespace_throws_argument_exception`. |
| 3 | Повторы и отказ OCR | Через реальные `OcrTool` и `ToolRegistry` проверить число открытий PDF и вызовов адаптера. Ошибки, отличные от тайм-аута, сохраняют свой код без повтора. При тайм-ауте первый поток закрывается до открытия свежего, повтор приводит к `Done` с реальной статистикой. | Добавлены тесты | [AiEdgeCaseTests.cs](../tests/TeamSlopworks.Application.Tests/AiEdgeCaseTests.cs), `test_document_plan_when_ocr_fails_with_non_timeout_error_does_not_retry` и `test_document_plan_when_ocr_times_out_once_reopens_fresh_stream_and_succeeds`. |
| 4 | Отмена и отказ внешнего сервиса | При отмене внешнего токена между попытками Dispatcher сохраняет `processing_interrupted` и пробрасывает отмену без повторного открытия PDF. Если адаптер бросает `OperationCanceledException` при активном внешнем токене, ToolInvoker возвращает `processing_failed`, и Dispatcher сохраняет этот результат. | Добавлены тесты | [AiEdgeCaseTests.cs](../tests/TeamSlopworks.Application.Tests/AiEdgeCaseTests.cs), `test_document_plan_when_cancelled_between_ocr_attempts_fails_as_interrupted` и `test_tool_invoker_when_tool_throws_unrequested_operation_canceled_maps_to_processing_failed`. |
| 5 | Граничные значения Unicode | Сочетание CRLF и пробельных символов даёт ноль слов. В кириллическом тексте эмодзи как отдельное слово считается одной руной. Пустая строка служит базовым случаем. | Добавлен тест | [AiEdgeCaseTests.cs](../tests/TeamSlopworks.Application.Tests/AiEdgeCaseTests.cs), `test_statistics_tool_when_text_has_unicode_surrogate_pairs_and_whitespace_counts_runes_and_words`. |
| 6 | Гонка | Восемь воркеров претендуют на одно задание. Один получает запись для Dispatcher, семь получают `null`, в хранилище статус `Running`. | Добавлен тест | [AiEdgeCaseTests.cs](../tests/TeamSlopworks.Application.Tests/AiEdgeCaseTests.cs), `test_inmemory_repository_when_concurrent_claim_only_one_worker_gets_job`. |
| 7 | Гонка | Регистрация инструментов во время обработки задания. | Отклонено | Контракт [ToolRegistry](../src/TeamSlopworks.Application/Tools/ToolRegistry.cs) отводит регистрацию на запуск приложения, после которого разрешены конкурентные чтения. |
| 8 | Контракт API | Клиентская отмена задания через `DELETE /jobs/{id}`. | Отклонено | Клиентская отмена исключена из v1 по [ADR-0003](adr/0003-no-job-cancellation.md). |
