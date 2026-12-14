using CSharpFunctionalExtensions;
using FileService.Contracts.Files;
using FileService.Core.ObjectStorage;
using FileService.Domain.MediaAssets;
using SharedKernel;

namespace FileService.Core.Files.GetFile;

/// <summary>
/// Выдаёт владельцу готового файла временное разрешение на скачивание из хранилища.
/// </summary>
public sealed class GetFileHandler(GetOwnedMediaAssetHandler getOwnedMediaAsset, IObjectStorage storage)
{
    public async Task<Result<GetFileResponse, Error>> Handle(Guid fileId, CancellationToken cancellationToken)
    {
        var ownedAsset = await getOwnedMediaAsset.Handle(fileId, cancellationToken);
        if (ownedAsset.IsFailure)
        {
            return ownedAsset.Error;
        }

        var asset = ownedAsset.Value;
        var reference = asset.StorageReference;

        // Ключ резервируется ещё при инициации. Выдаём ссылку только после подтверждения метаданных.
        if (asset.Status != AssetStatus.READY ||
            reference?.IsConfirmed != true ||
            reference.ActualSize is not { } size ||
            reference.DetectedContentType is not { } contentType)
        {
            return FileApplicationErrors.NotReady();
        }

        // Подписываем GET на каждый запрос. В БД остаются ключ и метаданные объекта.
        var signed = await storage.PresignGetAsync(reference.Key, cancellationToken);
        if (signed.IsFailure)
        {
            return signed.Error;
        }

        var content = signed.Value;
        return new GetFileResponse(
            asset.Id.Value,
            FileStatus.READY,
            new FileMetadataDto(
                asset.OriginalFileName.Value, size.Value, contentType.Value, reference.ETag?.Value, reference.Checksum?.Value),
            new PresignedRequestDto(content.Url, "GET", content.ExpiresAtUtc, content.RequiredHeaders));
    }
}