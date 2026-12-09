using System.Data.Common;
using CSharpFunctionalExtensions;
using FileService.Core.Files;
using FileService.Domain.MediaAssets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SharedKernel;

namespace FileService.Infrastructure.Postgres.Repositories;

/// <summary>
/// Реализация репозитория metadata на EF Core и Postgres.
/// DbContext — объект EF, который читает БД и отслеживает загруженные сущности.
/// И репозиторий, и Unit of Work получают один scoped DbContext текущего запроса.
/// </summary>
public sealed class MediaAssetsRepository(
    FileServiceDbContext dbContext,
    ILogger<MediaAssetsRepository> logger) : IMediaAssetsRepository
{
    /// <summary>
    /// Помечает новый агрегат для вставки при следующем SaveChangesAsync.
    /// Add не выполняет SQL INSERT сразу: это важно для единой точки сохранения всего сценария.
    /// </summary>
    /// <param name="asset">Asset, созданный и проверенный доменной фабрикой.</param>
    public void Add(MediaAsset asset) => dbContext.MediaAssets.Add(asset);

    /// <summary>
    /// Ищет одну доступную пользователю запись и переводит ожидаемые ошибки инфраструктуры в Error.
    /// Уникальный ID гарантирует не больше одной записи. Фильтр автора выполняется в SQL.
    /// </summary>
    /// <param name="id">Какой файл ищем.</param>
    /// <param name="uploaderId">Кто имеет право читать этот файл в первом flow.</param>
    /// <param name="cancellationToken">Отмена запроса; передаётся в асинхронный запрос EF.</param>
    public async Task<Result<MediaAsset, Error>> GetOwnedByIdAsync(
        MediaAssetId id,
        UploaderId uploaderId,
        CancellationToken cancellationToken)
    {
        // Если вызывающий код уже отменил операцию, не выполняем запрос к БД.
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // У модели уже есть глобальный фильтр soft delete: логически удалённые строки исключаются.
            // AutoInclude в конфигурации модели загружает StorageReference вместе с asset-ом.
            // Обычный запрос EF оставляет объект в change tracker: доменные изменения можно будет сохранить.
            var asset = await dbContext.MediaAssets.SingleOrDefaultAsync(
                value => value.Id == id && value.UploadedBy == uploaderId,
                cancellationToken);

            // Проверяем удаление ещё и в памяти. В этом DbContext кто-то мог уже вызвать Delete,
            // но пока не сохранить: SQL увидит старую строку, а EF вернёт её уже отслеживаемый экземпляр.
            // Для отсутствующего, чужого и удалённого файла ответ одинаков, без раскрытия его существования.
            return asset is null || asset.IsDeleted ? FileApplicationErrors.NotFound() : asset;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Фильтр catch отличает внутреннюю отмену/таймаут от отмены пользователем.
            // Если отменён именно переданный token, этот catch не срабатывает: отмена идёт выше как отмена операции.
            return FileApplicationErrors.ReadFailed();
        }
        catch (Exception exception) when (exception is DbException or TimeoutException)
        {
            // Проблемы подключения и ожидания БД относятся к инфраструктуре.
            // Подробность сохраняется в серверном логе, а клиент получает безопасную общую ошибку.
            // Не перехватываем вообще все исключения: ошибки программирования не выдаём за бизнес-отказы.
            logger.LogError(exception, "Failed to read a media asset");
            return FileApplicationErrors.ReadFailed();
        }
    }
}