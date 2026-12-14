# FS-3: контракт простой загрузки файла

Реализованы инициация, подтверждение и выдача файла. Устройство сценария и проверенные случаи описаны в [отчёте FS-3](FS-3-report.md).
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
      "Content-Type": "image/png",
      "If-None-Match": "*"
    }
  }
}
```

Ссылка в примере условная. `requiredHeaders` — полный набор headers, который
нужно скопировать из ответа, включая дополнительные headers, если provider
их потребует. Клиент не составляет этот набор самостоятельно.
S3-провайдер включает в подпись `If-None-Match: *`. Первый PUT создаёт объект,
а следующий PUT на занятый ключ возвращает `412 Precondition Failed`. Хранилище
сохраняет байты первой записи.

Ответ возвращается после сохранения asset-а и зарезервированного ключа.
Состояние — `UPLOADING`: `CreateForUpload → BeginUpload`.
`AWAITING_UPLOAD` — внутреннее состояние до резервирования ключа.
Перед выдачей подписи провайдер проверяет доступность бакета. При недоступности
хранилища инициация возвращает `503 storage.unavailable` без регистрации asset-а.

Клиент выполняет запрос с `upload.method`, неизменённым `upload.url`,
`upload.requiredHeaders` и исходным File/Blob как body. FormData, base64 и
JSON-обёртка для байтов не используются. Авторизационный header приложения
не переносится в запрос к storage; авторизация уже содержится в URL.

TTL задаётся сервером. Если PUT-ссылка истекла до успешной загрузки, клиент
начинает новый flow с новым fileId и ключом. Endpoint продления ссылки или
смены ключа клиентом не предусмотрен.

На локальном Compose-стенде nginx направляет `/api/files` и вложенные пути
в File Service. `S3_PUBLIC_ENDPOINT` задаёт адрес MinIO для браузера, например
`http://localhost:19000`. Если открываете приложение с другого origin, укажите
его в `MINIO_API_CORS_ALLOW_ORIGIN` и пересоздайте контейнер MinIO.
При отдельном bucket CORS разрешите `PUT` с `Content-Type` и `If-None-Match`:
правила bucket имеют приоритет над глобальной настройкой.

Форма находится на `/playground`. В DevTools → Network у запроса регистрации
`POST /api/files/uploads` тело JSON, а `OPTIONS` и `PUT` идут на публичный
origin MinIO. В Development форма принимает локальный JWT File Service
и передаёт его в запросах к API. После `READY` кнопка скачивания запрашивает
свежий GET URL. Для интеграционных тестов предусмотрена отдельная тестовая схема.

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

Для каждого успешного запроса создаётся свежая GET-ссылка. Ответ содержит
`Cache-Control: no-store`. В БД хранятся ключ и подтверждённые метаданные.
Для неготового asset-а возвращается `409 file.not_ready`.

## Статусы и ошибки

Публичные статусы соответствуют FS-1: AWAITING_UPLOAD (1), UPLOADING (2),
UPLOADED (3), READY (4), FAILED (5), DELETED (6).
Инициация возвращает UPLOADING; успешные completion и GET возвращают READY.

| Сценарий | HTTP | Код |
|---|---:|---|
| Битый JSON, пустое тело или ошибка проверки DTO | 400 | file.request.invalid |
| Невалидные поля, enum, привязка или политика | 400 | Доменный код валидации FS-1 |
| Размер не совпадает | 400 | file.size_mismatch |
| MIME не совпадает | 400 | file.mime_mismatch |
| Нет аутентификации | 401 | Код общего auth envelope |
| Asset отсутствует, чужой или удалён | 404 | file.not_found |
| Маршрут не найден, включая ID неверного формата | 404 | file.route.not_found |
| Метод не поддерживается маршрутом | 405 | file.method.not_allowed |
| Объект не загружен | 409 | file.upload.not_found |
| Completion в недопустимом статусе или повторный completion | 409 | file.invalid_transition |
| Конкурентное изменение | 409 | file.concurrent_update |
| GET для неготового asset-а | 409 | file.not_ready |
| Слишком большое тело запроса к File Service | 413 | file.request.too_large |
| Неподдерживаемый Content-Type тела запроса | 415 | file.request.unsupported_media_type |
| Неожиданная ошибка приложения | 500 | file.internal_error |
| Storage недоступен | 503 | storage.unavailable |

Наблюдаемое поведение для чужого, удалённого и отсутствующего asset-а одинаковое;
обращения в storage в этих случаях нет. При ошибках response не содержит
presigned URL. Ошибки provider-а преобразуются в Result/Error без выдачи
внутреннего storage key клиенту.

Ошибки чтения тела и проверки DTO содержат сообщения и путь поля, если MVC
его определил. Ошибки маршрутизации и неожиданные сбои в `/api/files`
используют тот же envelope. Ответы MinIO и инфраструктуры перед File Service
формируются соответствующими компонентами.

Контроллер сохраняет общий envelope для результатов обработчиков. Он возвращает
409 для `file.invalid_transition` и 503 для `storage.unavailable`,
остальные статусы определяются типом `Error` в SharedFramework.
