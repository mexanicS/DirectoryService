using CSharpFunctionalExtensions;
using FileService.Domain.MediaAssets;
using SharedKernel;

namespace FileService.Core.Files;

/// <summary>
/// Договор application-слоя с хранилищем metadata. Здесь нет зависимости от EF Core или Postgres.
/// Репозиторий работает с агрегатом MediaAsset вместе с его StorageReference, а не с байтами файла.
/// </summary>
public interface IMediaAssetsRepository
{
    /// <summary>
    /// Начинает отслеживать новый агрегат в текущем контексте работы.
    /// Этот вызов ещё не пишет в БД: запись произойдёт при IFileUnitOfWork.SaveChangesAsync.
    /// Разделение позволяет подготовить весь агрегат и сохранить его одним действием.
    /// </summary>
    /// <param name="asset">Проверенный доменный объект, который нужно добавить.</param>
    void Add(MediaAsset asset);

    /// <summary>
    /// Загружает не удалённый asset указанного автора вместе со StorageReference.
    /// Чужой, удалённый и отсутствующий asset возвращают одинаковый file.not_found:
    /// так API не раскрывает, какие чужие ID существуют.
    /// </summary>
    /// <param name="id">Типизированный ID файла из маршрута API.</param>
    /// <param name="uploaderId">Автор из ICurrentUser, а не из тела запроса.</param>
    /// <param name="cancellationToken">Отмена запроса: позволяет прекратить ожидание БД.</param>
    /// <remarks>
    /// Объект отслеживается контекстом: дальнейшие доменные изменения можно сохранить через Unit of Work.
    /// </remarks>
    Task<Result<MediaAsset, Error>> GetOwnedByIdAsync(
        MediaAssetId id,
        UploaderId uploaderId,
        CancellationToken cancellationToken);
}