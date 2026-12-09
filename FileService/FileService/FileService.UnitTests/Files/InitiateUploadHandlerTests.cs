using CSharpFunctionalExtensions;
using FileService.Contracts.Files;
using FileService.Core.Authentication;
using FileService.Core.Files;
using FileService.Core.Files.InitiateUpload;
using FileService.Core.ObjectStorage;
using FileService.Core.Persistence;
using FileService.Domain.MediaAssets;
using FileService.Domain.StorageReferences;
using SharedKernel;

namespace FileService.UnitTests.Files;

/// <summary>
/// Unit-проверки полного обработчика инициации с тестовыми зависимостями вместо реальных БД и S3.
/// Нас интересуют порядок действий, остановка при ошибке и данные ответа.
/// Реальное сохранение в Postgres и HTTP-обёртка проверяются интеграционные тесты.
/// </summary>
public class InitiateUploadHandlerTests
{
    /// <summary>
    /// Успешная цепочка: пользователь, presigning, добавление, сохранение, ответ.
    /// Проверяем серверный ключ, автора, согласованное UTC-время и передачу всех headers без потерь.
    /// UPLOADING и неподтверждённая StorageReference не должны ошибочно означать READY.
    /// </summary>
    [Fact]
    public async Task Success_ReservesServerKeyAndSavesBeforeReturningUploadInstruction()
    {
        var dependencies = new Dependencies();

        var result = await dependencies.Handler().Handle(Request(), default);

        Assert.True(result.IsSuccess);

        // Список вызовов проверяет именно порядок, а не только их наличие.
        // Следующие утверждения проверяют контракт результата и созданного агрегата; настоящих SQL/S3 здесь нет.
        Assert.Equal(new[] { "user", "presign", "add", "save" }, dependencies.Calls);
        var asset = Assert.IsType<MediaAsset>(dependencies.AddedAsset);
        Assert.Equal(dependencies.Owner, asset.UploadedBy);
        Assert.Equal(dependencies.Now.UtcDateTime, asset.CreatedAt);
        Assert.Equal(AssetStatus.UPLOADING, asset.Status);
        Assert.Equal(2, asset.Version);

        // Знак ! после StorageReference подавляет предупреждение nullable, но не проверяет null во время выполнения.
        // Здесь ссылка обязана существовать после BeginUpload; если домен нарушит это правило, тест завершится ошибкой.
        Assert.Equal($"originals/{asset.Id.Value:N}", asset.StorageReference!.Key.Value);
        Assert.Equal(asset.StorageReference.Key, Assert.Single(dependencies.SignedKeys));
        Assert.False(asset.StorageReference.IsConfirmed);
        Assert.Equal(asset.Id.Value, result.Value.FileId);
        Assert.Equal(FileStatus.UPLOADING, result.Value.Status);
        Assert.Equal("PUT", result.Value.Upload.Method);
        Assert.Equal(dependencies.Signed.Url, result.Value.Upload.Url);
        Assert.Equal(dependencies.Signed.ExpiresAtUtc, result.Value.Upload.ExpiresAtUtc);
        Assert.Equal(dependencies.Signed.RequiredHeaders, result.Value.Upload.RequiredHeaders);
        Assert.Equal("image/png", dependencies.SignedContentType!.Value);
    }

    /// <summary>
    /// Отказ аутентификации должен остановить сценарий раньше проверки metadata и любых внешних операций.
    /// </summary>
    [Fact]
    public async Task AnonymousUser_DoesNotReachStorageOrPersistence()
    {
        var dependencies = new Dependencies { Authenticated = false };

        var result = await dependencies.Handler().Handle(null, default);

        Assert.True(result.IsFailure);
        Assert.Equal("file.authentication.required", result.Error.Code);
        Assert.Equal(new[] { "user" }, dependencies.Calls);
    }

    /// <summary>
    /// Недопустимая категория, включая VIDEO, отклоняется до генерации URL и сохранения.
    /// </summary>
    /// <param name="kind">0 — неизвестное начальное значение enum, 3 — доменное видео, не поддерживаемое этим API.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task UnsupportedKind_DoesNotReachStorageOrPersistence(int kind)
    {
        var dependencies = new Dependencies();

        var result = await dependencies.Handler().Handle(Request() with { Kind = (FileKind)kind }, default);

        Assert.True(result.IsFailure);
        Assert.Equal("file.kind.invalid", result.Error.Code);
        Assert.Equal(new[] { "user" }, dependencies.Calls);
    }

    /// <summary>
    /// Заявка на аватар больше лимита по умолчанию не должна занимать запись в БД или получать PUT-ссылку.
    /// </summary>
    [Fact]
    public async Task PolicyViolation_DoesNotReachStorageOrPersistence()
    {
        var dependencies = new Dependencies();
        var request = Request() with { SizeBytes = 6L * 1024 * 1024 };

        var result = await dependencies.Handler().Handle(request, default);

        Assert.True(result.IsFailure);
        Assert.Equal("file.size_exceeded", result.Error.Code);
        Assert.Equal(new[] { "user" }, dependencies.Calls);
    }

    /// <summary>
    /// Если provider не смог подготовить URL, запись ещё не должна быть добавлена в репозиторий.
    /// Это предотвращает лишний незапущенный flow в БД при раннем техническом отказе.
    /// </summary>
    [Fact]
    public async Task PresigningFailure_DoesNotAddOrSaveAsset()
    {
        var dependencies = new Dependencies { PresignError = StorageErrors.Unavailable() };

        var result = await dependencies.Handler().Handle(Request(), default);

        Assert.True(result.IsFailure);
        Assert.Equal("storage.unavailable", result.Error.Code);
        Assert.Equal(new[] { "user", "presign" }, dependencies.Calls);
        Assert.Null(dependencies.AddedAsset);
    }

    /// <summary>
    /// Даже готовую подписанную ссылку нельзя возвращать, если metadata не сохранилась.
    /// Проверяем Error вместо успеха и подтверждаем, что Save был вызван ровно после Add.
    /// </summary>
    [Fact]
    public async Task SavingFailure_ReturnsErrorWithoutAnUploadResponse()
    {
        var dependencies = new Dependencies { SaveError = FileApplicationErrors.SaveFailed() };

        var result = await dependencies.Handler().Handle(Request(), default);

        Assert.True(result.IsFailure);
        Assert.Equal("file.persistence.save_failed", result.Error.Code);
        Assert.Equal(new[] { "user", "presign", "add", "save" }, dependencies.Calls);
    }

    /// <summary>
    /// Моделируем отмену во время ожидания provider-а: он уже вернул URL, но запрос больше не нужен.
    /// Обработчик должен заметить отмену до Add и не подменять её бизнес-ошибкой.
    /// </summary>
    [Fact]
    public async Task CancellationAfterPresigning_DoesNotAddAsset()
    {
        using var cancellation = new CancellationTokenSource();
        var dependencies = new Dependencies { CancelAfterPresign = cancellation };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            dependencies.Handler().Handle(Request(), cancellation.Token));

        Assert.Equal(new[] { "user", "presign" }, dependencies.Calls);
        Assert.Null(dependencies.AddedAsset);
    }

    /// <summary>
    /// Два одинаковых запроса инициации являются разными flow.
    /// Проверяем новые ID и ключи: клиент не должен переиспользовать storage key предыдущей попытки.
    /// </summary>
    [Fact]
    public async Task NewFlow_AlwaysGeneratesANewAssetAndKey()
    {
        var dependencies = new Dependencies();
        var handler = dependencies.Handler();
        var request = Request();

        var first = await handler.Handle(request, default);
        var second = await handler.Handle(request, default);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.NotEqual(first.Value.FileId, second.Value.FileId);
        Assert.Equal(2, dependencies.SignedKeys.Count);
        Assert.NotEqual(dependencies.SignedKeys[0], dependencies.SignedKeys[1]);
    }

    // Валидный запрос с MIME в разном регистре и пробелами: нормализация должна произойти до presigning.
    private static InitiateUploadRequest Request() =>
        new("avatar.png", " IMAGE/PNG ", 100, FileKind.IMAGE, FileUsageType.AVATAR, Guid.NewGuid());

    // Фиксированные часы делают проверки времени воспроизводимыми и независимыми от момента запуска теста.
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        // Подменяем только источник времени; обработчик использует обычный интерфейс TimeProvider.
        public override DateTimeOffset GetUtcNow() => now;
    }

    // Одна компактная заглушка реализует четыре интерфейса только для теста.
    // Настоящий обработчик получает её как разные зависимости и не знает, что они объединены.
    // Свойства задают исходы, а Calls и сохранённые аргументы позволяют проверить последовательность.
    private sealed class Dependencies : ICurrentUser, IObjectStorage, IMediaAssetsRepository, IFileUnitOfWork
    {
        // Валидный автор, которого обработчик должен записать в asset.
        public UploaderId Owner { get; } = UploaderId.Create(Guid.NewGuid()).Value;

        // Заранее известное время создания и резервирования ключа.
        public DateTimeOffset Now { get; } = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

        // Журнал наблюдений: user → presign → add → save. Это не production-лог.
        public List<string> Calls { get; } = [];

        // Все ключи, для которых запросили URL; помогает проверить новый ключ на каждую инициацию.
        public List<StorageKey> SignedKeys { get; } = [];

        // Объект, переданный в Add. Здесь он только запоминается, а не пишется в БД.
        public MediaAsset? AddedAsset { get; private set; }

        // Фактический аргумент presigning: должен быть уже нормализованным MIME.
        public MimeType? SignedContentType { get; private set; }

        // Переключатель успешного и анонимного пользователя в конкретном тесте.
        public bool Authenticated { get; init; } = true;

        // Если задана ошибка, provider-заглушка вернёт её вместо ссылки.
        public Error? PresignError { get; init; }

        // Если задана ошибка, Unit of Work-заглушка моделирует отказ сохранения.
        public Error? SaveError { get; init; }

        // Позволяет отменить запрос внутри presigning и проверить повторную проверку CancellationToken.
        public CancellationTokenSource? CancelAfterPresign { get; init; }

        // Готовый тестовый ответ provider-а. URL условный, в сеть с ним никто не обращается.
        // Дополнительный header проверяет, что ответ не ограничивается только Content-Type.
        public PresignedRequest Signed { get; } = new(
            new Uri("https://storage.example/files/originals/example?signature=example"),
            new DateTime(2026, 12, 2, 0, 15, 0, DateTimeKind.Utc),
            new Dictionary<string, string>
            {
                ["Content-Type"] = "image/png",
                ["x-amz-meta-test"] = "required",
            });

        // Собираем реальный обработчик с фабрикой, заглушками и фиксированными часами.
        public InitiateUploadHandler Handler() =>
            new(this, new UploadRequestFactory(FilePolicy.Default), this, this, this, new FixedClock(Now));

        // Регистрируем обращение и возвращаем настроенного автора либо AuthenticationRequired.
        public Result<UploaderId, Error> GetUploaderId()
        {
            Calls.Add("user");
            return Authenticated ? Owner : FileApplicationErrors.AuthenticationRequired();
        }

        // Запоминаем ключ и MIME; по настройке возвращаем ссылку, ошибку или сначала отменяем запрос.
        // Task.FromResult означает уже завершённую задачу: байтов и настоящей подписи здесь нет.
        public Task<Result<PresignedRequest, Error>> PresignPutAsync(
            StorageKey key, MimeType contentType, CancellationToken cancellationToken)
        {
            Calls.Add("presign");
            SignedKeys.Add(key);
            SignedContentType = contentType;

            // Оператор ?. вызывает Cancel только если конкретный тест задал источник отмены.
            // Так заглушка умеет моделировать отмену во время внешней операции без настоящего S3-запроса.
            CancelAfterPresign?.Cancel();
            return Task.FromResult<Result<PresignedRequest, Error>>(
                PresignError is { } error ? error : Signed);
        }

        // Только фиксируем переданный агрегат, чтобы проверки могли увидеть его состояние.
        public void Add(MediaAsset asset)
        {
            Calls.Add("add");
            AddedAsset = asset;
        }

        // Моделируем успех или ошибку Unit of Work. Атомарность настоящей БД проверяется в интеграционные тесты.
        public Task<UnitResult<Error>> SaveChangesAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add("save");
            return Task.FromResult<UnitResult<Error>>(
                SaveError is { } error ? error : Result.Success<Error>());
        }

        // Ниже методы, которые инициация вызывать не должна: создание bucket, GET, metadata, удаление и чтение asset-а.
        // NotSupportedException выявляет ошибочное расширение сценария в тесте; это не обработка бизнес-кейса сервиса.
        public Task<UnitResult<Error>> EnsureBucketAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<PresignedRequest, Error>> PresignGetAsync(
            StorageKey key, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Result<ObjectMetadata, Error>> GetMetadataAsync(
            StorageKey key, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<UnitResult<Error>> DeleteAsync(StorageKey key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<MediaAsset, Error>> GetOwnedByIdAsync(
            MediaAssetId id, UploaderId uploaderId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}