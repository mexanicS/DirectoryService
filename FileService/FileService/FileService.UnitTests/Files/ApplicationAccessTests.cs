using CSharpFunctionalExtensions;
using FileService.Core.Authentication;
using FileService.Core.Files;
using FileService.Domain.MediaAssets;
using SharedKernel;

namespace FileService.UnitTests.Files;

/// <summary>
/// Unit-тесты общего шага доступа к asset-у.
/// Здесь проверяется порядок проверок и передача автора/ID в репозиторий.
/// Сам SQL-фильтр владельца проверяется отдельно на настоящем Postgres.
/// </summary>
public class ApplicationAccessTests
{
    /// <summary>
    /// До чтения БД нужно проверить пользователя и UUID.
    /// Для анонимного пользователя и Guid.Empty ожидаем разные понятные ошибки, но в обоих случаях ReadCalls равен нулю.
    /// </summary>
    /// <param name="authenticated">Если true, пользователь есть, но ID файла пустой; если false, пользователя нет.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Access_DoesNotQueryRepositoryForUnauthenticatedUserOrInvalidId(bool authenticated)
    {
        var repository = new CapturingRepository();
        var user = new StubCurrentUser(authenticated ? UploaderId.Create(Guid.NewGuid()).Value : null);
        var handler = new GetOwnedMediaAssetHandler(user, repository);

        var result = await handler.Handle(authenticated ? Guid.Empty : Guid.NewGuid(), default);

        Assert.True(result.IsFailure);
        Assert.Equal(0, repository.ReadCalls);
        Assert.Equal(authenticated ? "file.id.empty" : "file.authentication.required", result.Error.Code);
    }

    /// <summary>
    /// Обработчик обязан передать репозиторию именно ID маршрута и автора из ICurrentUser.
    /// Заглушка возвращает NotFound: тесту важны аргументы вызова и передача ошибки наверх.
    /// </summary>
    [Fact]
    public async Task Access_PassesCurrentOwnerAndRouteIdToRepository()
    {
        var owner = UploaderId.Create(Guid.NewGuid()).Value;
        var id = Guid.NewGuid();
        var repository = new CapturingRepository();
        var handler = new GetOwnedMediaAssetHandler(new StubCurrentUser(owner), repository);

        var result = await handler.Handle(id, default);

        Assert.Equal(1, repository.ReadCalls);
        Assert.Equal(id, repository.RequestedId!.Value);
        Assert.Equal(owner, repository.RequestedOwner);
        Assert.True(result.IsFailure);
        Assert.Equal("file.not_found", result.Error.Code);
    }

    /// <summary>
    /// Уже отменённый запрос должен завершиться отменой .NET и не обращаться в репозиторий.
    /// Отмена не подменяется ошибкой file.not_found или ошибкой БД.
    /// </summary>
    [Fact]
    public async Task Access_PropagatesCallerCancellationWithoutQuerying()
    {
        var repository = new CapturingRepository();
        var handler = new GetOwnedMediaAssetHandler(
            new StubCurrentUser(UploaderId.Create(Guid.NewGuid()).Value), repository);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            handler.Handle(Guid.NewGuid(), new CancellationToken(true)));

        Assert.Equal(0, repository.ReadCalls);
    }

    // Тестовая замена ICurrentUser. Непустой uploader означает найденного пользователя, null — отказ аутентификации.
    // В этой заглушке нет HttpContext: тест намеренно изолирует application-логику от ASP.NET.
    private sealed class StubCurrentUser(UploaderId? uploader) : ICurrentUser
    {
        // Возвращаем заранее заданный исход, чтобы тест не зависел от настоящих claims.
        public Result<UploaderId, Error> GetUploaderId() =>
            uploader is null ? FileApplicationErrors.AuthenticationRequired() : uploader;
    }

    // Репозиторий-наблюдатель: только запоминает число вызовов и аргументы.
    // Он не имитирует SQL-поиск владельца; эту гарантию дают интеграционные тесты.
    private sealed class CapturingRepository : IMediaAssetsRepository
    {
        // Счётчик позволяет доказать, что при ранней ошибке чтение вообще не начиналось.
        public int ReadCalls { get; private set; }

        // Какой ID реально дошёл до репозитория; null означает отсутствие вызова.
        public MediaAssetId? RequestedId { get; private set; }

        // Какой автор реально дошёл до репозитория.
        public UploaderId? RequestedOwner { get; private set; }

        // Общий обработчик доступа не должен добавлять файлы.
        // NotSupportedException в заглушке сразу выявит неожиданный вызов; это не бизнес-ошибка рабочего сервиса.
        public void Add(MediaAsset asset) => throw new NotSupportedException();

        // Сохраняем наблюдения и возвращаем заранее выбранный NotFound без реальной БД.
        // Task.FromResult создаёт уже готовую задачу: никакое внешнее ожидание здесь не выполняется.
        public Task<Result<MediaAsset, Error>> GetOwnedByIdAsync(
            MediaAssetId id, UploaderId uploaderId, CancellationToken cancellationToken)
        {
            ReadCalls++;
            RequestedId = id;
            RequestedOwner = uploaderId;
            return Task.FromResult<Result<MediaAsset, Error>>(FileApplicationErrors.NotFound());
        }
    }
}