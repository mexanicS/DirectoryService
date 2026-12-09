# FS-3: application-слой, инициация и владелец

Реализован общий application-слой для следующих пунктов upload flow.
HTTP-контракт описан в [FS-3-simple-upload-api.md](FS-3-simple-upload-api.md).

## Инициация загрузки

`POST /api/files/uploads` принимает JSON metadata и вызывает
`InitiateUploadHandler`. Обработчик получает автора из `ICurrentUser`,
создаёт asset через `UploadRequestFactory`, генерирует server-side ключ,
вызывает BeginUpload и PresignPutAsync, затем сохраняет агрегат одним commit.

Ответ с fileId, UPLOADING и PUT-инструкцией возвращается только после
успешного сохранения. Presigned URL, срок действия и обязательные headers
передаются из provider-а без изменений; метод равен PUT.
При ошибке presigning агрегат не добавляется в репозиторий. При ошибке БД
клиент получает Result/Error без upload URL. Истёкшая ссылка не продлевается:
новый запрос создаёт новый asset и ключ.

Фабрика преобразует DTO в доменные VO и вызывает MediaAsset.CreateForUpload.
Правила привязки и FilePolicy проверяются в домене один раз.
Неизвестные числовые enum, VIDEO и LESSON_VIDEO отклоняются до преобразования.
Числовые коды Contracts и Domain соответствуют FS-1 и проверены тестами.

Отдельный подготовительный обработчик и промежуточный UploadDefinition убраны:
для полного сценария достаточно одного обработчика и одной фабрики.
`AddFileApplication` регистрирует FilePolicy.Default и TimeProvider.System
через TryAdd, позволяя хосту предоставить свою политику и часы.

Controller принимает только application/json; multipart и бинарное тело
не поддерживаются. Загрузка байтов напрямую в storage и completion относятся
к следующим пунктам.

## Текущий пользователь

В Core находится `ICurrentUser`; ASP.NET-адаптер `HttpCurrentUser`
находится в Web. Core не зависит от HttpContext.

Адаптер читает `sub` или `ClaimTypes.NameIdentifier` только у
аутентифицированных identities. ID должен быть непустым UUID. При наличии
нескольких claims все они должны обозначать один UUID; противоречащие
или невалидные claims отклоняются. Claims анонимных identities игнорируются.

Отсутствие аутентификации возвращает Error.Authentication с кодом
`file.authentication.required`; отсутствие валидного, однозначного ID —
`file.identity.invalid`. Заголовки, body и query string не служат источником автора.

Адаптер использует уже аутентифицированный HttpContext.User и сам не
валидирует JWT или другие credentials. В Web подключён стандартный
authentication middleware, но конкретная схема ещё не задана: issuer и
audience пока отсутствуют. Без аутентифицированных claims endpoint возвращает
401 через Result/Error. Тестовая схема существует только в integration tests;
подстановка пользователя через заголовки приложения не добавляется.
В SharedFramework 0.1.0 Authentication ошибочно отображается в 500; controller
для этого случая явно возвращает 401 с тем же общим Envelope.Error.

## Общая проверка доступа

`GetOwnedMediaAssetHandler` используется будущими completion и GET.
Он проверяет текущего пользователя и ID файла, затем передаёт репозиторию
типизированные MediaAssetId и UploaderId.

`IMediaAssetsRepository.GetOwnedByIdAsync` ищет файл по ID и автору,
сохраняя EF-фильтр soft delete. Чужой, удалённый и отсутствующий asset
возвращают одну ошибку `file.not_found` с одинаковым сообщением.
Загруженный агрегат отслеживается EF и включает StorageReference.

Проверки допустимого статуса, чтение metadata из storage и выдача GET URL
добавляются в соответствующих следующих пунктах. У общего обработчика
доступа нет зависимости от storage provider-а.

## Репозиторий и сохранение

В Core определены `IMediaAssetsRepository` и `IFileUnitOfWork`.
В Postgres реализованы `MediaAssetsRepository` и `FileUnitOfWork`.
Обе реализации scoped и используют один FileServiceDbContext.

`Add` только добавляет агрегат в change tracker. Единственная точка записи —
`IFileUnitOfWork.SaveChangesAsync`; EF сохраняет агрегат и storage reference
одним атомарным сохранением.

- optimistic concurrency по существующему Version возвращает
  Error.Conflict `file.concurrent_update`;
- нарушение уникальности возвращает Error.Conflict `file.persistence_conflict`;
- ошибки чтения/записи БД возвращают Error.Failure
  `file.persistence.read_failed` / `file.persistence.save_failed`;
- отмена вызывающим кодом сохраняет семантику CancellationToken и не
  превращается в бизнес-ошибку.

После неуспешного сохранения с Result/Error change tracker очищается.
Повторная попытка должна заново загрузить агрегат, чтобы не записать устаревшие
изменения. Публичные ошибки не содержат connection string или внутренний ключ.

## Проверки

Unit-тесты покрывают извлечение и конфликты claims, отказ анонимному пользователю,
инициацию с автором из ICurrentUser, отказ при ошибке presigning/сохранения, преобразование контрактов в
домен, применение внедрённой политики и отказ от обращения к репозиторию
при ошибке аутентификации или ID.

Postgres-тесты проверяют реальную фильтрацию владельца и удаления,
отслеживание и загрузку storage reference, явный commit, optimistic concurrency,
атомарный rollback при конфликте ключей и распространение отмены.
Для них используется существующий PostgresFixture; S3 и лицензия AIStor не нужны.

HTTP-тесты запускают реальный Web host и Postgres с тестовой аутентификацией и заменой IObjectStorage. Проверяются JSON/envelope, metadata и ключ в БД, запрет подмены автора/ключа и отказ принимать байты. Реальный S3 PUT проверяется отдельно в следующем пункте.