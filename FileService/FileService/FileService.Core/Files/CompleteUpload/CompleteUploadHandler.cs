using CSharpFunctionalExtensions;
using FileService.Contracts.Files;
using FileService.Core.ObjectStorage;
using FileService.Core.Persistence;
using FileService.Domain.MediaAssets;
using FileService.Domain.StorageReferences;
using SharedKernel;

namespace FileService.Core.Files.CompleteUpload;

/// <summary>
/// Подтверждает прямую загрузку по данным хранилища и сохраняет готовый файл в БД.
/// </summary>
public sealed class CompleteUploadHandler(
    GetOwnedMediaAssetHandler getOwnedMediaAsset,
    IObjectStorage storage,
    IFileUnitOfWork unitOfWork,
    FilePolicy policy,
    TimeProvider timeProvider)
{
    public async Task<Result<CompleteUploadResponse, Error>> Handle(
        Guid fileId,
        CancellationToken cancellationToken)
    {
        // Сначала проверяем владельца и статус. Чужой, удалённый или уже готовый файл не проверяем в MinIO.
        var ownedAsset = await getOwnedMediaAsset.Handle(fileId, cancellationToken);
        if (ownedAsset.IsFailure)
        {
            return ownedAsset.Error;
        }

        var asset = ownedAsset.Value;
        if (asset.Status != AssetStatus.UPLOADING)
        {
            return FileErrors.InvalidTransition(asset.Status, nameof(MediaAsset.ConfirmUpload));
        }

        var reference = asset.StorageReference;
        if (reference is null)
        {
            return FileErrors.StorageNotConfirmed();
        }

        // Ключ уже сохранён при инициации. Провайдер читает только метаданные объекта по этому ключу.
        var metadata = await storage.GetMetadataAsync(reference.Key, cancellationToken);
        if (metadata.IsFailure)
        {
            // Ошибка провайдера может содержать внутренний ключ. Клиенту возвращаем ошибку загрузки.
            return metadata.Error.Type == ErrorType.NOT_FOUND
                ? FileApplicationErrors.UploadNotFound()
                : metadata.Error;
        }

        var actualSize = FileSize.Create(metadata.Value.Size);
        if (actualSize.IsFailure)
        {
            return FileErrors.SizeMismatch();
        }

        var actualContentType = MimeType.Create(metadata.Value.ContentType);
        if (actualContentType.IsFailure)
        {
            return FileErrors.MimeMismatch();
        }

        // ETag сохраняем как метку хранилища. SHA-256 текущий провайдер не возвращает.
        ETag? etag = null;
        if (metadata.Value.ETag is { } storedETag)
        {
            var parsedETag = ETag.Create(storedETag);
            if (parsedETag.IsFailure)
            {
                return parsedETag.Error;
            }

            etag = parsedETag.Value;
        }

        // Домен сравнивает фактические данные с заявкой и повторно применяет FilePolicy.
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var confirmation = asset.ConfirmUpload(
            reference.Key, actualSize.Value, actualContentType.Value, etag: etag, policy: policy, now: now);
        if (confirmation.IsFailure)
        {
            return confirmation.Error;
        }

        var ready = asset.MarkReady(now);
        if (ready.IsFailure)
        {
            return ready.Error;
        }

        // Одно сохранение записывает READY и фактические метаданные вместе.
        var save = await unitOfWork.SaveChangesAsync(cancellationToken);
        if (save.IsFailure)
        {
            return save.Error;
        }

        return new CompleteUploadResponse(
            asset.Id.Value,
            FileStatus.READY,
            new FileMetadataDto(
                asset.OriginalFileName.Value,
                actualSize.Value.Value,
                actualContentType.Value.Value,
                etag?.Value,
                ChecksumSha256: null));
    }
}