using System.Data.Common;
using CSharpFunctionalExtensions;
using FileService.Core.Files;
using FileService.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using SharedKernel;

namespace FileService.Infrastructure.Postgres.Persistence;

/// <summary>
/// Сохраняет изменения агрегата через общий с репозиторием DbContext.
/// Один SaveChangesAsync записывает metadata и storage reference атомарно: обе записи вместе или ни одной.
/// Это транзакция БД, а не общая транзакция с object storage; presigning сам не создаёт объект.
/// </summary>
public sealed class FileUnitOfWork(
    FileServiceDbContext dbContext,
    ILogger<FileUnitOfWork> logger) : IFileUnitOfWork
{
    /// <summary>
    /// Единая точка записи для обработчиков Core: успех либо Error без отдельного результата.
    /// При возвращённой ошибке отслеживание очищается, чтобы поздний Save не записал старые изменения.
    /// После такого отказа нужно заново загрузить агрегат, а не повторять сохранение того же состояния.
    /// </summary>
    /// <param name="cancellationToken">Отмена вызывающим кодом не преобразуется в обычную ошибку сохранения.</param>
    public async Task<UnitResult<Error>> SaveChangesAsync(CancellationToken cancellationToken)
    {
        // Не начинаем запись, если запрос уже отменён.
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // EF собирает SQL для всех отслеживаемых изменений и сохраняет их одной единицей работы.
            // Result.Success сообщает только об успешной записи. Состояние файла меняется доменными методами, не здесь.
            await dbContext.SaveChangesAsync(cancellationToken);
            return Result.Success<Error>();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Если отмена возникла внутри инфраструктуры, возвращаем техническую ошибку и забываем ожидающие записи изменения.
            // При отменённом token вызывающего кода фильтр не сработает: OperationCanceledException уйдёт выше.
            dbContext.ChangeTracker.Clear();
            return FileApplicationErrors.SaveFailed();
        }
        catch (DbUpdateConcurrencyException)
        {
            // Оптимистическая конкуренция: EF сравнивает Version с той, которую прочитал запрос.
            // Если другой запрос успел изменить asset, нельзя перезаписать его более старой версией.
            // Вместо исключения для этого ожидаемого конфликта возвращаем file.concurrent_update.
            dbContext.ChangeTracker.Clear();
            return FileApplicationErrors.ConcurrentUpdate();
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Ограничение UNIQUE защищает идентификаторы и storage key от дублирования.
            // Если БД обнаружила такую коллизию, возвращаем конфликт, а не общий 500 с текстом Postgres.
            dbContext.ChangeTracker.Clear();
            return FileApplicationErrors.PersistenceConflict();
        }
        catch (Exception exception) when (
            exception is DbUpdateException or DbException or TimeoutException)
        {
            // Остальные ожидаемые сбои БД превращаем в безопасный Error и записываем подробность в серверный лог.
            // Clear очищает только память текущего DbContext: это не удаление строк из БД.
            // EF отвечает за атомарность SQL-операций, а Clear — только за отслеживание объектов в памяти.
            dbContext.ChangeTracker.Clear();
            logger.LogError(exception, "Failed to save media assets");
            return FileApplicationErrors.SaveFailed();
        }
    }
}