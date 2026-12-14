using FileService.Core.Files;
using FileService.Domain.MediaAssets;
using FileService.Domain.StorageReferences;
using FileService.Infrastructure.Postgres;
using FileService.Infrastructure.Postgres.Persistence;
using FileService.Infrastructure.Postgres.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SharedKernel;

namespace FileService.IntegrationTests;

/// <summary>
/// Интеграционные проверки репозитория и Unit of Work на настоящем Postgres.
/// PostgresFixture запускает отдельный тестовый контейнер и применяет миграции.
/// Для этого класса не нужны object storage, S3-ссылки или лицензия AIStor.
/// </summary>
public class MediaAssetsRepositoryTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    /// <summary>
    /// Add должен менять только память EF: другой DbContext не увидит строку до Save.
    /// После сохранения проверяем загрузку StorageReference вместе с asset-ом и обычное отслеживание EF.
    /// </summary>
    [Fact]
    public async Task Add_RequiresExplicitSave_AndOwnedLookupLoadsTrackedAggregateWithStorage()
    {
        var asset = CreateAsset();
        Assert.True(asset.BeginUpload(Key(asset)).IsSuccess);
        await using var context = fixture.CreateContext();
        var repository = Repository(context);
        repository.Add(asset);

        await using (var beforeSave = fixture.CreateContext())
        {
            Assert.False(await beforeSave.MediaAssets.AnyAsync(value => value.Id == asset.Id));
        }

        Assert.True((await UnitOfWork(context).SaveChangesAsync(default)).IsSuccess);

        // Отсоединяем уже известные EF объекты, чтобы следующий поиск действительно проверял загрузку из БД.
        // Clear не удаляет строки: очищается только память текущего контекста.
        context.ChangeTracker.Clear();

        var restored = await repository.GetOwnedByIdAsync(asset.Id, asset.UploadedBy, default);

        Assert.True(restored.IsSuccess);
        Assert.Equal(EntityState.Unchanged, context.Entry(restored.Value).State);
        Assert.Equal(Key(asset), restored.Value.StorageReference!.Key);
        Assert.Equal(AssetStatus.UPLOADING, restored.Value.Status);
    }

    /// <summary>
    /// Реальный SQL должен скрывать чужую и удалённую запись так же, как отсутствующую.
    /// Также проверяем удаление только в памяти текущего DbContext до очередного сохранения.
    /// </summary>
    [Fact]
    public async Task MissingForeignAndDeletedAssets_ReturnTheSameNotFoundError()
    {
        var asset = CreateAsset();
        var deleted = CreateAsset(asset.UploadedBy);
        Assert.True(deleted.Delete().IsSuccess);
        await using var context = fixture.CreateContext();
        var repository = Repository(context);
        repository.Add(asset);
        repository.Add(deleted);
        Assert.True((await UnitOfWork(context).SaveChangesAsync(default)).IsSuccess);
        context.ChangeTracker.Clear();

        var missing = await repository.GetOwnedByIdAsync(MediaAssetId.New(), asset.UploadedBy, default);
        var foreign = await repository.GetOwnedByIdAsync(asset.Id, UploaderId.Create(Guid.NewGuid()).Value, default);
        var removed = await repository.GetOwnedByIdAsync(deleted.Id, deleted.UploadedBy, default);

        Assert.True(missing.IsFailure);
        Assert.True(foreign.IsFailure);
        Assert.True(removed.IsFailure);
        Assert.Equal("file.not_found", missing.Error.Code);

        // Error не обязан сравниваться по значениям как record. Сериализация сравнивает содержимое ответа, а не ссылки на объекты.
        // Код, тип и сообщение не должны позволять отличить чужой файл от отсутствующего.
        Assert.Equal(missing.Error.Serialize(), foreign.Error.Serialize());
        Assert.Equal(missing.Error.Serialize(), removed.Error.Serialize());
        Assert.Empty(context.ChangeTracker.Entries<MediaAsset>());

        var owned = await repository.GetOwnedByIdAsync(asset.Id, asset.UploadedBy, default);
        Assert.True(owned.IsSuccess);

        // Delete пока изменит только отслеживаемый объект. Запрос к БД ещё может видеть старую активную строку.
        // Репозиторий обязан заметить IsDeleted и у возвращённого EF экземпляра.
        Assert.True(owned.Value.Delete().IsSuccess);
        var pendingDeletion = await repository.GetOwnedByIdAsync(asset.Id, asset.UploadedBy, default);
        Assert.True(pendingDeletion.IsFailure);
        Assert.Equal(missing.Error.Serialize(), pendingDeletion.Error.Serialize());
    }

    /// <summary>
    /// Два контекста читают одну Version. Первый сохраняет переход, а второй пытается записать устаревшие данные.
    /// Ожидаем Result с конфликтом и очищенный tracker; состояние первого запроса остаётся в БД.
    /// </summary>
    [Fact]
    public async Task StaleUpdate_ReturnsConflictAndDiscardsPendingChanges()
    {
        var asset = CreateAsset();
        await using (var setup = fixture.CreateContext())
        {
            Repository(setup).Add(asset);
            Assert.True((await UnitOfWork(setup).SaveChangesAsync(default)).IsSuccess);
        }

        // Отдельные DbContext имитируют независимые HTTP-запросы, читающие одну исходную Version.
        await using var first = fixture.CreateContext();
        await using var second = fixture.CreateContext();
        var winner = await Repository(first).GetOwnedByIdAsync(asset.Id, asset.UploadedBy, default);
        var stale = await Repository(second).GetOwnedByIdAsync(asset.Id, asset.UploadedBy, default);
        Assert.True(winner.Value.BeginUpload(Key(asset)).IsSuccess);
        Assert.True(stale.Value.Delete().IsSuccess);
        Assert.True((await UnitOfWork(first).SaveChangesAsync(default)).IsSuccess);

        var result = await UnitOfWork(second).SaveChangesAsync(default);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.CONFLICT, result.Error.Type);
        Assert.Equal("file.concurrent_update", result.Error.Code);
        Assert.Empty(second.ChangeTracker.Entries());

        await using var verification = fixture.CreateContext();
        var restored = await Repository(verification).GetOwnedByIdAsync(asset.Id, asset.UploadedBy, default);
        Assert.Equal(AssetStatus.UPLOADING, restored.Value.Status);
        Assert.NotNull(restored.Value.StorageReference);
    }

    /// <summary>
    /// Намеренно резервируем один storage key для двух разных файлов и сохраняем их вместе.
    /// UNIQUE должен отклонить запись, Unit of Work — вернуть конфликт, а транзакция — не оставить половину данных.
    /// </summary>
    [Fact]
    public async Task DuplicateStorageKey_ReturnsConflictAndRollsBackBothAggregates()
    {
        var first = CreateAsset();
        var second = CreateAsset(first.UploadedBy);
        Assert.True(first.BeginUpload(Key(first)).IsSuccess);
        Assert.True(second.BeginUpload(Key(first)).IsSuccess);
        await using var context = fixture.CreateContext();
        var repository = Repository(context);
        repository.Add(first);
        repository.Add(second);

        var result = await UnitOfWork(context).SaveChangesAsync(default);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.CONFLICT, result.Error.Type);
        Assert.Equal("file.persistence_conflict", result.Error.Code);
        Assert.Empty(context.ChangeTracker.Entries());

        await using var verification = fixture.CreateContext();
        Assert.False(await verification.MediaAssets.AnyAsync(value => value.Id == first.Id || value.Id == second.Id));
    }

    /// <summary>
    /// Уже отменённый token должен сохранить семантику отмены и при чтении, и при сохранении.
    /// OperationCanceledException здесь технический сигнал отмены, а не обычная бизнес-ошибка.
    /// </summary>
    [Fact]
    public async Task CallerCancellation_IsNotConvertedToDatabaseFailure()
    {
        await using var context = fixture.CreateContext();
        var token = new CancellationToken(true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Repository(context).GetOwnedByIdAsync(MediaAssetId.New(), UploaderId.Create(Guid.NewGuid()).Value, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UnitOfWork(context).SaveChangesAsync(token));
    }

    // Создаём реальную реализацию с тестовым контекстом. NullLogger отключает вывод логов, а не обработку ошибок.
    private static MediaAssetsRepository Repository(FileServiceDbContext context) =>
        new(context, NullLogger<MediaAssetsRepository>.Instance);

    // Передаём тот же DbContext, что репозиторию: так Unit of Work сохраняет именно его tracked-изменения.
    private static FileUnitOfWork UnitOfWork(FileServiceDbContext context) =>
        new(context, NullLogger<FileUnitOfWork>.Instance);

    // Минимальный валидный asset. Заданный owner позволяет создавать связанные проверки одного пользователя.
    private static MediaAsset CreateAsset(UploaderId? owner = null) =>
        MediaAsset.CreateForUpload(
            MediaKind.IMAGE, UsageType.AVATAR,
            FileName.Create("avatar.png").Value, MimeType.Create("image/png").Value,
            FileSize.Create(100).Value, owner ?? UploaderId.Create(Guid.NewGuid()).Value,
            DraftId.Create(Guid.NewGuid()).Value).Value;

    // Детерминированный тестовый ключ из ID. Здесь файл в storage не создаётся.
    private static StorageKey Key(MediaAsset asset) =>
        StorageKey.Create($"originals/{asset.Id.Value:N}").Value;
}