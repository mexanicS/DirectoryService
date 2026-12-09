# FS-3: контракт простой загрузки файла

Статус: DTO и HTTP-контракт зафиксированы; POST /api/files/uploads реализован.
Completion, получение файла и полный HTTP mapping ошибок остаются следующими пунктами.
Описание реализации: [application-слой и инициация](FS-3-application-layer.md).

Контракты находятся в `FileService.Contracts/Files`, namespace
`FileService.Contracts.Files`. Проект не зависит от Domain, ASP.NET или S3 SDK.

## Общие правила

- Все три операции требуют аутентификации. Автор определяется из claims,
  клиент не задаёт `uploadedBy`. В первом flow доступ имеет автор asset-а.
- API принимает JSON metadata. Байты отправляются отдельным PUT непосредственно
  в object storage.
- JSON использует camelCase. Enum сериализуются строками в UPPER_SNAKE_CASE
  благодаря конвертерам в Contracts; в таблицах ниже приведены также их
  стабильные числовые коды из FS-1. Конвертеры допускают числовой ввод;
  application-валидация должна проверять, что значение определено.
- Время передаётся в UTC в ISO 8601 с суффиксом `Z`. Размер — число байтов
  типа `long`, без округления до KiB/MiB.
- Успешные DTO передаются внутри существующего envelope
  `Shared.Framework.EndpointResults.EndpointResult<T>`. Все ошибки также
  проходят через общий envelope; отдельную модель envelope здесь не вводим.
  JSON-примеры ниже показывают только payload DTO.
- `storageKey` не является входом API. Сервер генерирует и хранит его сам.
- Этот контракт не включает multipart, uploadId, parts, список файлов и удаление.

## POST /api/files/uploads

Body: `InitiateUploadRequest`. Успех: HTTP 200,
`EndpointResult<InitiateUploadResponse>`.

| Поле | Тип | Правило |
|---|---|---|
| fileName | string | Отображаемое имя; правила FileName из FS-1 |
| contentType | string | Базовый MIME без параметров; правила MimeType и FilePolicy из FS-1 |
| sizeBytes | long | Больше нуля, не превышает лимит назначения |
| kind | FileKind | IMAGE (1) либо DOCUMENT (2) |
| usageType | FileUsageType | Одно из назначений в таблице ниже |
| draftId | UUID или null | Непустой ID черновика; взаимоисключён с entityReference |
| entityReference | EntityReferenceDto или null | type и непустой id; взаимоисключена с draftId |

Нужно передать ровно один вариант: `draftId` или `entityReference`.
Формат entity type и ID проверяется по FS-1; DTO не содержит моделей чужих сервисов.

| usageType | Код | kind | MIME | Максимум |
|---|---:|---|---|---:|
| AVATAR | 1 | IMAGE | image/jpeg, image/png, image/webp | 5 MiB |
| COURSE_COVER | 2 | IMAGE | image/jpeg, image/png, image/webp | 10 MiB |
| MARKDOWN_IMAGE | 3 | IMAGE | image/jpeg, image/png, image/webp | 10 MiB |
| ATTACHMENT | 4 | DOCUMENT | application/pdf, text/plain, application/msword, application/vnd.openxmlformats-officedocument.wordprocessingml.document | 25 MiB |
| PREVIEW | 6 | IMAGE | image/jpeg, image/png, image/webp | 5 MiB |

Значения лимитов — текущие defaults FS-1. Источник правил при реализации —
`FilePolicy`, а не отдельная копия лимитов в DTO. Видеозагрузка не входит
в этот endpoint; код 5 (LESSON_VIDEO) здесь не поддерживается.

Пример запроса:

```json
{
  "fileName": "avatar.png",
  "contentType": "image/png",
  "sizeBytes": 1024,
  "kind": "IMAGE",
  "usageType": "AVATAR",
  "entityReference": {
    "type": "user",
    "id": "30f8dd1f-fb2f-4ae3-83fd-43feafc4ce38"
  }
}
```

Пример payload ответа:

```json
{
  "fileId": "c5834f57-6670-48cc-848e-7e53cb6ce168",
  "status": "UPLOADING",
  "upload": {
    "url": "https://storage.example/files/originals/c5834f57667048cc848e7e53cb6ce168?signature=example",
    "method": "PUT",
    "expiresAtUtc": "2026-12-02T10:15:00Z",
    "requiredHeaders": {
      "Content-Type": "image/png"
    }
  }
}
```

Ссылка в примере условная. `requiredHeaders` — полный набор headers, который
нужно скопировать из ответа, включая дополнительные headers, если provider
их потребует. Клиент не составляет этот набор самостоятельно.

Ответ возвращается после сохранения asset-а и зарезервированного ключа.
Состояние — `UPLOADING`: `CreateForUpload → BeginUpload`.
`AWAITING_UPLOAD` — внутреннее состояние до резервирования ключа.

Клиент выполняет запрос с `upload.method`, неизменённым `upload.url`,
`upload.requiredHeaders` и исходным File/Blob как body. FormData, base64 и
JSON-обёртка для байтов не используются. Авторизационный header приложения
не переносится в запрос к storage; авторизация уже содержится в URL.

TTL задаётся сервером. Если PUT-ссылка истекла до успешной загрузки, клиент
начинает новый flow с новым fileId и ключом. Endpoint продления ссылки или
смены ключа клиентом не предусмотрен.

## POST /api/files/{fileId}/complete

`fileId` — UUID из маршрута. Тело запроса отсутствует; отдельного
`CompleteUploadRequest` нет. Успех: HTTP 200,
`EndpointResult<CompleteUploadResponse>`.

Клиент не передаёт URL, storage key, размер, MIME, ETag или checksum.
Источник metadata — результат чтения объекта provider-ом по сохранённому ключу.

Успех разрешён только из `UPLOADING`. Backend проверяет metadata и выполняет
`ConfirmUpload → MarkReady` с одним сохранением. Ответ содержит `READY`
и подтверждённую metadata:

```json
{
  "fileId": "c5834f57-6670-48cc-848e-7e53cb6ce168",
  "status": "READY",
  "metadata": {
    "fileName": "avatar.png",
    "sizeBytes": 1024,
    "contentType": "image/png",
    "eTag": "\"storage-etag\"",
    "checksumSha256": null
  }
}
```

`metadata.fileName` — валидированное отображаемое имя из asset-а.
Размер, content type и ETag поступают из storage. ETag — непрозрачная строка,
не SHA-256. `checksumSha256` заполняется только при наличии подтверждённого
SHA-256 от provider-а; текущий FS-2 возвращает размер, Content-Type и ETag,
поэтому checksum остаётся null. Content-Type из storage не доказывает
фактический формат содержимого.

При отсутствии объекта или несовпадении metadata успех не возвращается;
asset остаётся `UPLOADING`. Повторный completion для `READY` — конфликт,
что соответствует FS-1. Completion уже загруженного объекта допустим после
истечения PUT-ссылки: факт загрузки всё равно проверяется через provider.

## GET /api/files/{fileId}

`fileId` — UUID из маршрута. Тело запроса отсутствует.
Успех: HTTP 200, `EndpointResult<GetFileResponse>`.

После проверки владельца только для `READY` с подтверждённой storage reference
возвращаются `fileId`, `status`, `metadata` того же формата, что у completion,
и `content` типа `PresignedRequestDto`:

```json
{
  "fileId": "c5834f57-6670-48cc-848e-7e53cb6ce168",
  "status": "READY",
  "metadata": {
    "fileName": "avatar.png",
    "sizeBytes": 1024,
    "contentType": "image/png",
    "eTag": "\"storage-etag\"",
    "checksumSha256": null
  },
  "content": {
    "url": "https://storage.example/files/originals/c5834f57667048cc848e7e53cb6ce168?signature=example-get",
    "method": "GET",
    "expiresAtUtc": "2026-12-02T10:20:00Z",
    "requiredHeaders": {}
  }
}
```

Для каждого успешного запроса создаётся свежая GET-ссылка. Она не сохраняется
в БД. Для неготового asset-а возвращается ошибка, а не DTO с URL.

## Статусы и ошибки

Публичные статусы соответствуют FS-1: AWAITING_UPLOAD (1), UPLOADING (2),
UPLOADED (3), READY (4), FAILED (5), DELETED (6).
Инициация возвращает UPLOADING; успешные completion и GET возвращают READY.

| Сценарий | HTTP | Код |
|---|---:|---|
| Невалидные поля, enum, привязка или политика | 400 | Доменный код валидации FS-1 |
| Размер не совпадает | 400 | file.size_mismatch |
| MIME не совпадает | 400 | file.mime_mismatch |
| Нет аутентификации | 401 | Код общего auth envelope |
| Asset отсутствует, чужой или удалён | 404 | file.not_found |
| Объект не загружен | 409 | file.upload.not_found |
| Completion в недопустимом статусе или повторный completion | 409 | file.invalid_transition |
| Конкурентное изменение | 409 | file.concurrent_update |
| GET для неготового asset-а | 409 | file.not_ready |
| Storage недоступен | 503 | storage.unavailable |

Наблюдаемое поведение для чужого, удалённого и отсутствующего asset-а одинаковое;
обращения в storage в этих случаях нет. При ошибках response не содержит
presigned URL. Ошибки provider-а преобразуются в Result/Error без выдачи
внутреннего storage key клиенту.

Это целевой HTTP mapping. В следующих пунктах нужно подключить его к общему
envelope: в текущем домене `file.invalid_transition` имеет тип Validation,
а `storage.unavailable` — Failure. Само добавление Contracts этого не меняет.
