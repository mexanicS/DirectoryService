using CSharpFunctionalExtensions;
using FileService.Contracts.Files;
using FileService.Core.Authentication;
using FileService.Core.ObjectStorage;
using FileService.Core.Persistence;
using SharedKernel;

namespace FileService.Core.Files.InitiateUpload;

/// <summary>
/// Выполняет первую фазу загрузки: регистрирует asset и выдаёт разрешение на прямой PUT.
/// Asset (MediaAsset) — запись с метаданными файла и его статусом, а не сами байты.
/// Handler — обработчик одного сценария; он связывает домен, storage provider и сохранение в БД.
/// Файл через этот класс не проходит: вход содержит только metadata.
/// </summary>
/// <remarks>
/// currentUser определяет автора, requestFactory проверяет DTO и создаёт агрегат.
/// storage выдаёт подписанный URL, repository отслеживает агрегат, unitOfWork сохраняет его.
/// timeProvider предоставляет время и позволяет подставить фиксированные часы в тестах.
/// Зависимости приходят через DI: обработчик не создаёт соединение с БД или S3-клиент самостоятельно.
/// Provider здесь означает реализацию IObjectStorage для конкретного объектного хранилища, например S3.
/// </remarks>
public sealed class InitiateUploadHandler(
    ICurrentUser currentUser,
    UploadRequestFactory requestFactory,
    IObjectStorage storage,
    IMediaAssetsRepository repository,
    IFileUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    /// <summary>
    /// Возвращает PUT-инструкцию только после успешного сохранения metadata.
    /// async/await позволяет ожидать внешние операции, не удерживая поток во время ожидания.
    /// Ожидаемые отказы возвращаются через Result/Error. Отмена запроса сохраняет стандартную семантику .NET.
    /// </summary>
    /// <param name="request">Имя, заявленные MIME и размер, назначение и привязка. Байтов здесь нет.</param>
    /// <param name="cancellationToken">Сигнал отмены, передаваемый далее в storage и БД.</param>
    public async Task<Result<InitiateUploadResponse, Error>> Handle(
        InitiateUploadRequest? request,
        CancellationToken cancellationToken)
    {
        // Если запрос уже отменён, не начинаем работу.
        // OperationCanceledException здесь означает отмену операции, а не бизнес-ошибку загрузки.
        cancellationToken.ThrowIfCancellationRequested();

        // 1. Автор приходит из аутентифицированных claims.
        // Мы не доверяем полю uploadedBy из JSON: такого поля вообще нет в DTO.
        var uploader = currentUser.GetUploaderId();
        if (uploader.IsFailure)
        {
            return uploader.Error;
        }

        // 2. Берём одно время UTC для создания и BeginUpload, чтобы переходы были согласованы.
        // Фабрика проверит metadata и создаст AWAITING_UPLOAD только в памяти.
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var creation = requestFactory.Create(request, uploader.Value, now);
        if (creation.IsFailure)
        {
            return creation.Error;
        }

        var asset = creation.Value;

        // 3. Ключ строится на сервере из нового ID asset-а, а не из имени файла или пути от клиента.
        // Новый запрос инициации создаёт новый ID и ключ; истёкший flow не возобновляется сменой ключа.
        var key = StorageKeyGenerator.CreateOriginal(asset.Id);
        if (key.IsFailure)
        {
            return key.Error;
        }

        // 4. Домен резервирует ключ в StorageReference и меняет статус на UPLOADING.
        // Это ещё не запись объекта в storage и не подтверждение его существования.
        var beginUpload = asset.BeginUpload(key.Value, now);
        if (beginUpload.IsFailure)
        {
            return beginUpload.Error;
        }

        // 5. Provider создаёт временную подписанную PUT-ссылку с обязательными headers.
        // Само получение ссылки не загружает файл. Браузер воспользуется ею отдельным запросом.
        // Делаем это до добавления в репозиторий: при отказе presigning не останется записи о незапущенном flow.
        var presign = await storage.PresignPutAsync(key.Value, asset.ContentType, cancellationToken);
        if (presign.IsFailure)
        {
            return presign.Error;
        }

        // После ожидания provider-а запрос мог быть отменён. В таком случае даже не начинаем отслеживать asset.
        // Затем Add лишь помечает объект новым, а SaveChangesAsync записывает весь агрегат одним сохранением.
        cancellationToken.ThrowIfCancellationRequested();
        repository.Add(asset);
        var save = await unitOfWork.SaveChangesAsync(cancellationToken);

        // 6. Ошибка БД возвращается как Error. PUT URL не попадёт клиенту, если metadata не сохранена.
        // Повторный запрос сможет начать новый flow с другим asset-ом.
        if (save.IsFailure)
        {
            return save.Error;
        }

        // 7. Только после сохранения собираем ответ. URL, срок действия и headers берём у provider-а без изменений.
        // UPLOADING сообщает, что загрузка ожидается; READY появится только после будущего completion.
        var upload = presign.Value;
        return new InitiateUploadResponse(
            asset.Id.Value,
            FileStatus.UPLOADING,
            new PresignedRequestDto(upload.Url, "PUT", upload.ExpiresAtUtc, upload.RequiredHeaders));
    }
}