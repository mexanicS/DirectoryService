using CSharpFunctionalExtensions;
using FileService.Core.Authentication;
using FileService.Domain.MediaAssets;
using SharedKernel;

namespace FileService.Core.Files;

/// <summary>
/// Общий application-шаг проверки доступа для будущих completion и получения файла.
/// Сначала определяем пользователя, затем ищем только его не удалённый asset.
/// </summary>
/// <remarks>
/// Статус для конкретной операции проверит её обработчик. Этот класс не выдаёт URL
/// и не обращается в object storage: наличие права на metadata ещё не означает готовность файла.
/// </remarks>
public sealed class GetOwnedMediaAssetHandler(
    ICurrentUser currentUser,
    IMediaAssetsRepository repository)
{
    /// <summary>
    /// Проверяет входной ID и загружает доступный пользователю агрегат.
    /// Неаутентифицированный запрос и неверный UUID не должны доходить до репозитория.
    /// </summary>
    /// <param name="fileId">Обычный Guid из маршрута, который нужно превратить в доменный MediaAssetId.</param>
    /// <param name="cancellationToken">Отмена ожидания БД передаётся без преобразования в бизнес-ошибку.</param>
    public async Task<Result<MediaAsset, Error>> Handle(
        Guid fileId,
        CancellationToken cancellationToken)
    {
        // Отменённый запрос не должен выполнять лишнее чтение БД.
        cancellationToken.ThrowIfCancellationRequested();

        // Источник автора тот же, что при создании: ICurrentUser, а не параметры клиента.
        var uploader = currentUser.GetUploaderId();
        if (uploader.IsFailure)
        {
            return uploader.Error;
        }

        // Guid.Empty не является допустимым ID файла. Фабрика VO возвращает Error вместо обычного исключения.
        var id = MediaAssetId.Create(fileId);
        if (id.IsFailure)
        {
            return id.Error;
        }

        // Репозиторий получает одновременно ID файла и автора: нельзя случайно забыть фильтр владельца.
        // Чужая, удалённая и отсутствующая запись дадут один и тот же file.not_found.
        return await repository.GetOwnedByIdAsync(id.Value, uploader.Value, cancellationToken);
    }
}