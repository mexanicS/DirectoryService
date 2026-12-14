using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using CSharpFunctionalExtensions;
using FileService.Contracts.Files;
using FileService.Core.ObjectStorage;
using FileService.Domain.MediaAssets;
using FileService.Domain.StorageReferences;
using FileService.Web.Controllers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace FileService.IntegrationTests;

/// <summary>
/// Проверки HTTP-сценариев загрузки и скачивания через настоящий ASP.NET-конвейер и тестовый Postgres.
/// WebApplicationFactory отправляет HTTP-запросы в приложение в памяти, не открывая сетевой порт.
/// Подменяются только аутентификация и IObjectStorage: настоящую загрузку байтов эти тесты не выполняют.
/// </summary>
public class InitiateUploadEndpointTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    /// <summary>
    /// Отправляем JSON, получаем общий envelope и PUT-инструкцию, затем читаем фактическую запись в БД.
    /// Проверяем автора из claims, серверный ключ и неподтверждённую metadata: клиент ещё ничего не загрузил.
    /// </summary>
    [Fact]
    public async Task ValidRequest_PersistsUploadingAssetAndReturnsStorageInstruction()
    {
        var owner = Guid.NewGuid();
        var draftId = Guid.NewGuid();
        var storage = new StubStorage();
        await using var factory = Factory(storage, owner);
        using var client = Client(factory);

        using var response = await client.PostAsJsonAsync("/api/files/uploads", new
        {
            FileName = "  Аватар.PNG  ",
            ContentType = " IMAGE/PNG ",
            SizeBytes = 100,
            Kind = FileKind.IMAGE,
            UsageType = FileUsageType.AVATAR,
            DraftId = draftId,

            // Намеренно пытаемся передать лишние поля. Их нет в DTO, поэтому MVC их не использует.
            // Ни автор, ни storage key не должны зависеть от этих значений.
            UploadedBy = Guid.NewGuid(),
            StorageKey = "client/supplied",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Проверяем реальный JSON HTTP-ответа, а не только объект, возвращённый обработчиком.
        // Полезные данные находятся внутри result общей обёртки, поэтому сначала извлекаем её.
        using var envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(envelope.RootElement.GetProperty("isError").GetBoolean());
        var payload = envelope.RootElement.GetProperty("result").Deserialize<InitiateUploadResponse>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(payload);
        Assert.Equal(FileStatus.UPLOADING, payload.Status);
        Assert.Equal("PUT", payload.Upload.Method);
        Assert.Equal(storage.ExpiresAtUtc, payload.Upload.ExpiresAtUtc);
        Assert.Equal("image/png", payload.Upload.RequiredHeaders["Content-Type"]);
        Assert.Equal("required", payload.Upload.RequiredHeaders["x-amz-meta-test"]);

        // Новый контекст не знает объектов обработчика и читает уже сохранённые строки из настоящего Postgres.
        // Это подтверждает, что успешный HTTP-ответ пришёл после сохранения.
        await using var context = fixture.CreateContext();
        var id = MediaAssetId.Create(payload.FileId).Value;
        var asset = await context.MediaAssets.SingleAsync(value => value.Id == id);
        Assert.Equal(owner, asset.UploadedBy.Value);
        Assert.Equal(draftId, asset.DraftId!.Value);
        Assert.Equal("Аватар.PNG", asset.OriginalFileName.Value);
        Assert.Equal("image/png", asset.ContentType.Value);
        Assert.Equal(100, asset.Size.Value);
        Assert.Equal(AssetStatus.UPLOADING, asset.Status);
        Assert.Equal(2, asset.Version);
        Assert.Equal($"originals/{payload.FileId:N}", asset.StorageReference!.Key.Value);
        Assert.Equal(asset.StorageReference.Key.Value, storage.SignedKey!.Value);
        Assert.Contains(asset.StorageReference.Key.Value, payload.Upload.Url.AbsolutePath);

        // UPLOADING хранит только резервирование. ActualSize, Content-Type, ETag и checksum ещё не подтверждены.
        // Они должны появиться из provider-а на completion, а не из сообщения клиента при инициации.
        Assert.False(asset.StorageReference.IsConfirmed);
        Assert.Null(asset.StorageReference.ActualSize);
        Assert.Null(asset.StorageReference.DetectedContentType);
        Assert.Null(asset.StorageReference.ETag);
        Assert.Null(asset.StorageReference.Checksum);
        Assert.Equal(1, storage.PresignCalls);
    }

    /// <summary>
    /// Без тестового пользователя нужен 401 в общем envelope, без обращения к presigning и без новой строки в БД.
    /// </summary>
    [Fact]
    public async Task AnonymousRequest_ReturnsAuthenticationEnvelopeWithoutRegisteringAsset()
    {
        var storage = new StubStorage();
        var request = Request();
        await using var factory = Factory(storage, null);
        using var client = Client(factory);

        using var response = await client.PostAsJsonAsync("/api/files/uploads", request);

        await AssertError(response, HttpStatusCode.Unauthorized, "file.authentication.required");
        await AssertNotRegistered(request, storage);
    }

    /// <summary>
    /// MIME документа для аватара нарушает FilePolicy. Ожидаем 400 и отсутствие внешних действий.
    /// </summary>
    [Fact]
    public async Task PolicyViolation_ReturnsValidationEnvelopeWithoutRegisteringAsset()
    {
        var storage = new StubStorage();
        var request = Request() with { ContentType = "application/pdf" };
        await using var factory = Factory(storage, Guid.NewGuid());
        using var client = Client(factory);

        using var response = await client.PostAsJsonAsync("/api/files/uploads", request);

        await AssertError(response, HttpStatusCode.BadRequest, "file.mime_not_allowed");
        await AssertNotRegistered(request, storage);
    }

    [Theory]
    [InlineData("{", "$")]
    [InlineData("""{"contentType":"text/plain","sizeBytes":3,"kind":"DOCUMENT","usageType":"ATTACHMENT"}""", "FileName")]
    [InlineData("", null)]
    public async Task InvalidBody_ReturnsValidationEnvelopeBeforePresigning(string body, string? field)
    {
        var storage = new StubStorage();
        await using var factory = Factory(storage, Guid.NewGuid());
        using var client = Client(factory);
        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/api/files/uploads", content);

        await AssertError(response, HttpStatusCode.BadRequest, "file.request.invalid");
        using var envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains(envelope.RootElement.GetProperty("errorList").EnumerateArray(), error =>
            string.Equals(error.GetProperty("invalidField").GetString(), field, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        Assert.Equal(0, storage.PresignCalls);
    }

    /// <summary>
    /// Отказ provider-а не должен оставлять зарегистрированный flow или выдавать временный доступ.
    /// Проверяем Error в HTTP и отсутствие записи по уникальному draft ID этого запроса.
    /// </summary>
    [Fact]
    public async Task PresigningFailure_ReturnsErrorWithoutRegisteringAssetOrExposingUrl()
    {
        var storage = new StubStorage { FailPresigning = true };
        var request = Request();
        await using var factory = Factory(storage, Guid.NewGuid());
        using var client = Client(factory);

        using var response = await client.PostAsJsonAsync("/api/files/uploads", request);

        await AssertError(response, HttpStatusCode.ServiceUnavailable, "storage.unavailable");
        await using var context = fixture.CreateContext();
        var draftId = DraftId.Create(request.DraftId!.Value).Value;
        Assert.False(await context.MediaAssets.AnyAsync(value => value.DraftId == draftId));
        Assert.Equal(1, storage.PresignCalls);
    }

    /// <summary>
    /// Бинарное тело и multipart запрещены: endpoint принимает metadata в JSON, а не файл.
    /// Ожидаем 415 от MVC и отсутствие вызова presigning.
    /// </summary>
    /// <param name="contentType">Один из неподдерживаемых Content-Type, передаваемых в InlineData.</param>
    [Theory]
    [InlineData("application/octet-stream")]
    [InlineData("multipart/form-data")]
    public async Task FileBody_IsRejectedBeforeCallingHandler(string contentType)
    {
        var storage = new StubStorage();
        await using var factory = Factory(storage, Guid.NewGuid());
        using var client = Client(factory);
        using var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

        using var response = await client.PostAsync("/api/files/uploads", content);

        await AssertError(response, HttpStatusCode.UnsupportedMediaType, "file.request.unsupported_media_type");
        Assert.Equal(0, storage.PresignCalls);
    }

    [Theory]
    [InlineData("/api/files/invalid-uuid", HttpStatusCode.NotFound, "file.route.not_found")]
    [InlineData("/api/files/uploads", HttpStatusCode.MethodNotAllowed, "file.method.not_allowed")]
    public async Task RoutingError_ReturnsEnvelopeWithOriginalStatus(string path, HttpStatusCode status, string code)
    {
        var storage = new StubStorage();
        await using var factory = Factory(storage, Guid.NewGuid());
        using var client = Client(factory);

        using var response = await client.GetAsync(path);

        await AssertError(response, status, code);
        if (status == HttpStatusCode.MethodNotAllowed)
        {
            Assert.Contains("POST", response.Content.Headers.Allow);
        }

        Assert.Equal(0, storage.PresignCalls);
    }

    [Fact]
    public async Task UnexpectedFailure_ReturnsEnvelopeWithoutExceptionDetails()
    {
        const string exceptionMessage = "Internal presigner failure details";
        var storage = new StubStorage { PresignException = new InvalidOperationException(exceptionMessage) };
        await using var factory = Factory(storage, Guid.NewGuid());
        using var client = Client(factory);

        using var response = await client.PostAsJsonAsync("/api/files/uploads", Request());

        await AssertError(response, HttpStatusCode.InternalServerError, "file.internal_error");
        Assert.DoesNotContain(exceptionMessage, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task CompleteUpload_WaitsForObjectThenPersistsMetadataAndRejectsRepeat()
    {
        var storage = new StubStorage();
        await using var factory = Factory(storage, Guid.NewGuid());
        using var client = Client(factory);
        var fileId = await RegisterUpload(client);
        var completeUrl = $"/api/files/{fileId}/complete";

        // Первая попытка приходит до PUT. Ошибка хранилища не должна раскрывать ключ объекта.
        using var missing = await client.PostAsync(completeUrl, content: null);
        await AssertError(missing, HttpStatusCode.Conflict, "file.upload.not_found");
        Assert.DoesNotContain(storage.SignedKey!.Value, await missing.Content.ReadAsStringAsync());

        // Теперь заглушка возвращает данные, которые MinIO обычно отдаёт после PUT.
        const string etag = "\"saved-by-storage\"";
        storage.StoredMetadata = new ObjectMetadata(100, "image/png", etag);
        using var completed = await client.PostAsync(completeUrl, content: null);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);

        using var envelope = JsonDocument.Parse(await completed.Content.ReadAsStringAsync());
        Assert.False(envelope.RootElement.GetProperty("isError").GetBoolean());
        var payload = envelope.RootElement.GetProperty("result").Deserialize<CompleteUploadResponse>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(payload);
        Assert.Equal(fileId, payload.FileId);
        Assert.Equal(FileStatus.READY, payload.Status);
        Assert.Equal(new FileMetadataDto("avatar.png", 100, "image/png", etag, null), payload.Metadata);

        // Отдельный DbContext подтверждает, что READY и метаданные уже записаны в Postgres.
        await using var context = fixture.CreateContext();
        var id = MediaAssetId.Create(fileId).Value;
        var asset = await context.MediaAssets.SingleAsync(value => value.Id == id);
        Assert.Equal(AssetStatus.READY, asset.Status);
        Assert.NotNull(asset.StorageReference);
        Assert.True(asset.StorageReference.IsConfirmed);
        Assert.Equal(storage.SignedKey, asset.StorageReference.Key);
        Assert.Equal(storage.SignedKey, storage.LastMetadataKey);
        Assert.Equal(100, asset.StorageReference.ActualSize?.Value);
        Assert.Equal("image/png", asset.StorageReference.DetectedContentType?.Value);
        Assert.Equal(etag, asset.StorageReference.ETag?.Value);
        Assert.Null(asset.StorageReference.Checksum);

        using var repeated = await client.PostAsync(completeUrl, content: null);
        await AssertError(repeated, HttpStatusCode.Conflict, "file.invalid_transition");
        Assert.Equal(2, storage.MetadataCalls);
    }

    [Theory]
    [InlineData(0, "image/png", HttpStatusCode.BadRequest, "file.size_mismatch")]
    [InlineData(99, "image/png", HttpStatusCode.BadRequest, "file.size_mismatch")]
    [InlineData(100, "image/jpeg", HttpStatusCode.BadRequest, "file.mime_mismatch")]
    [InlineData(100, null, HttpStatusCode.ServiceUnavailable, "storage.unavailable")]
    public async Task CompleteUpload_OnFailureLeavesUploadPending(
        int size,
        string? contentType,
        HttpStatusCode status,
        string code)
    {
        var storage = new StubStorage
        {
            StoredMetadata = contentType is null ? null : new ObjectMetadata(size, contentType),
            FailReadingMetadata = contentType is null,
        };
        await using var factory = Factory(storage, Guid.NewGuid());
        using var client = Client(factory);
        var fileId = await RegisterUpload(client);

        using var response = await client.PostAsync($"/api/files/{fileId}/complete", content: null);
        await AssertError(response, status, code);

        // Отказ не меняет ни статус, ни версию, ни отметку о подтверждении в БД.
        await using var context = fixture.CreateContext();
        var id = MediaAssetId.Create(fileId).Value;
        var asset = await context.MediaAssets.SingleAsync(value => value.Id == id);
        Assert.Equal(AssetStatus.UPLOADING, asset.Status);
        Assert.Equal(2, asset.Version);
        Assert.False(asset.StorageReference!.IsConfirmed);
    }

    [Fact]
    public async Task CompleteAndGet_RejectForeignAndDeletedAssetsBeforeAccessingStorage()
    {
        var storage = new StubStorage();
        await using var factory = Factory(storage, Guid.NewGuid());
        using var client = Client(factory);
        var fileId = await RegisterUpload(client);
        var completeUrl = $"/api/files/{fileId}/complete";

        await using var otherFactory = Factory(storage, Guid.NewGuid());
        using var otherClient = Client(otherFactory);
        using var foreign = await otherClient.PostAsync(completeUrl, content: null);
        await AssertError(foreign, HttpStatusCode.NotFound, "file.not_found");
        using var foreignGet = await otherClient.GetAsync($"/api/files/{fileId}");
        await AssertError(foreignGet, HttpStatusCode.NotFound, "file.not_found");

        await using var context = fixture.CreateContext();
        var id = MediaAssetId.Create(fileId).Value;
        var asset = await context.MediaAssets.SingleAsync(value => value.Id == id);
        Assert.True(asset.Delete().IsSuccess);
        await context.SaveChangesAsync();

        using var deleted = await client.PostAsync(completeUrl, content: null);
        await AssertError(deleted, HttpStatusCode.NotFound, "file.not_found");
        using var deletedGet = await client.GetAsync($"/api/files/{fileId}");
        await AssertError(deletedGet, HttpStatusCode.NotFound, "file.not_found");
        Assert.Equal(0, storage.MetadataCalls);
        Assert.Equal(0, storage.DownloadCalls);
    }

    [Fact]
    public async Task GetFile_PresignsOnEveryRequestAfterCompletion()
    {
        const string etag = "\"saved-by-storage\"";
        var storage = new StubStorage { StoredMetadata = new ObjectMetadata(100, "image/png", etag) };
        await using var factory = Factory(storage, Guid.NewGuid());
        using var client = Client(factory);
        var fileId = await RegisterUpload(client);
        var fileUrl = $"/api/files/{fileId}";

        using var pending = await client.GetAsync(fileUrl);
        await AssertError(pending, HttpStatusCode.Conflict, "file.not_ready");
        Assert.Equal(0, storage.DownloadCalls);

        using var complete = await client.PostAsync(fileUrl + "/complete", content: null);
        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);

        using var first = await client.GetAsync(fileUrl);
        using var second = await client.GetAsync(fileUrl);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.True(first.Headers.CacheControl?.NoStore);

        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        using var secondBody = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var initial = firstBody.RootElement.GetProperty("result").Deserialize<GetFileResponse>(json);
        var renewed = secondBody.RootElement.GetProperty("result").Deserialize<GetFileResponse>(json);
        Assert.NotNull(initial);
        Assert.NotNull(renewed);
        Assert.Equal(fileId, initial.FileId);
        Assert.Equal(FileStatus.READY, initial.Status);
        Assert.Equal(new FileMetadataDto("avatar.png", 100, "image/png", etag, null), initial.Metadata);
        Assert.Equal("GET", initial.Content.Method);
        Assert.Contains(storage.SignedKey!.Value, initial.Content.Url.AbsolutePath);
        Assert.Equal(initial.Metadata, renewed.Metadata);
        Assert.True(renewed.Content.ExpiresAtUtc > initial.Content.ExpiresAtUtc);
        Assert.Equal(2, storage.DownloadCalls);
    }

    [Fact]
    public async Task CompleteUpload_ConcurrentRequestsPersistOnlyOneConfirmation()
    {
        var bothReadAsset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        var storage = new StubStorage
        {
            StoredMetadata = new ObjectMetadata(100, "image/png", "\"saved-by-storage\""),
            BeforeReadingMetadata = cancellationToken =>
            {
                // Оба HTTP-запроса уже прочитали одну версию UPLOADING до изменения записи.
                if (Interlocked.Increment(ref arrivals) == 2)
                {
                    bothReadAsset.TrySetResult();
                }

                return bothReadAsset.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            },
        };
        await using var factory = Factory(storage, Guid.NewGuid());
        using var client = Client(factory);
        var fileId = await RegisterUpload(client);
        var completeUrl = $"/api/files/{fileId}/complete";

        var firstRequest = client.PostAsync(completeUrl, content: null);
        var secondRequest = client.PostAsync(completeUrl, content: null);
        var responses = await Task.WhenAll(firstRequest, secondRequest);
        using var first = responses[0];
        using var second = responses[1];
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
        var conflict = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
        await AssertError(conflict, HttpStatusCode.Conflict, "file.concurrent_update");

        await using var context = fixture.CreateContext();
        var id = MediaAssetId.Create(fileId).Value;
        var asset = await context.MediaAssets.SingleAsync(value => value.Id == id);
        Assert.Equal(AssetStatus.READY, asset.Status);
        Assert.Equal(4, asset.Version);
        Assert.True(asset.StorageReference!.IsConfirmed);
    }

    private static async Task<Guid> RegisterUpload(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync("/api/files/uploads", Request());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return envelope.RootElement.GetProperty("result").GetProperty("fileId").GetGuid();
    }

    // Клиент обращается к TestServer в памяти. HTTPS-адрес не требует реального TLS-порта
    // и не включает лишний redirect middleware при проверке бизнес-ответов.
    private static HttpClient Client(ApiFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    // Валидный шаблон с новым draft ID: проверки отсутствия записи не зависят от других тестов.
    private static InitiateUploadRequest Request() =>
        new("avatar.png", "image/png", 100, FileKind.IMAGE, FileUsageType.AVATAR, Guid.NewGuid());

    // Общий набор проверок стандартного envelope: HTTP-статус, IsError, errorList и стабильный код.
    // Подписанный URL не должен утечь ни в успешном поле результата, ни в тексте ошибки.
    private static async Task AssertError(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        using var envelope = JsonDocument.Parse(body);
        Assert.True(envelope.RootElement.GetProperty("isError").GetBoolean());
        Assert.Equal(JsonValueKind.Null, envelope.RootElement.GetProperty("result").ValueKind);
        Assert.Contains(
            envelope.RootElement.GetProperty("errorList").EnumerateArray(),
            error => error.GetProperty("code").GetString() == code);
        Assert.DoesNotContain("https://storage.example", body);
    }

    // Получаем строку подключения именно к контейнеру PostgresFixture и передаём тестовому Web host.
    // Dev-БД и production-credentials приложения здесь не используются.
    private ApiFactory Factory(StubStorage storage, Guid? owner)
    {
        using var context = fixture.CreateContext();
        return new ApiFactory(context.Database.GetConnectionString()!, storage, owner);
    }

    // Ищем запись по уникальному draft ID запроса и проверяем, что presigning даже не вызывался.
    private async Task AssertNotRegistered(InitiateUploadRequest request, StubStorage storage)
    {
        await using var context = fixture.CreateContext();
        var draftId = DraftId.Create(request.DraftId!.Value).Value;
        Assert.False(await context.MediaAssets.AnyAsync(value => value.DraftId == draftId));
        Assert.Equal(0, storage.PresignCalls);
    }

    // Настраивает приложение только для тестов. FilesController служит публичным типом-якорем сборки Web:
    // WebApplicationFactory находит точку запуска по этой сборке и запускает обычный Program.
    // Контроллер не вызывается напрямую — проходят маршрутизация, JSON binding, DI и формирование HTTP-ответа.
    private sealed class ApiFactory(string connectionString, StubStorage storage, Guid? owner)
        : WebApplicationFactory<FilesController>
    {
        // Переопределения выполняются для тестового хоста и не изменяют production-регистрации в исходном Program.
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Не загружаем настройки среды Development и задаём собственную конфигурацию теста.
            // Миграции уже применил PostgresFixture. S3-параметры фиктивные: provider ниже будет заменён.
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Database"] = connectionString,
                    ["Database:ApplyMigrations"] = "false",
                    ["S3:Endpoint"] = "https://storage.example",
                    ["S3:PublicEndpoint"] = "https://storage.example",
                    ["S3:AccessKey"] = "test-access",
                    ["S3:SecretKey"] = "test-secret",
                    ["S3:BucketName"] = "test-files",
                    ["S3:Region"] = "us-east-1",
                }));

            // Удаляем только регистрацию IObjectStorage и подставляем наблюдаемую заглушку.
            // Тестовая auth-схема сформирует claims из owner; она существует исключительно в тестовой сборке.
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IObjectStorage>();
                services.AddSingleton<IObjectStorage>(storage);
                services.AddAuthentication("test")
                    .AddScheme<TestAuthenticationOptions, TestAuthenticationHandler>(
                        "test", options => options.UserId = owner);
            });
        }
    }

    // Параметры тестовой схемы: заданный UserId означает вход, null — анонимный запрос.
    private sealed class TestAuthenticationOptions : AuthenticationSchemeOptions
    {
        // Значение задаёт фабрика теста. Это не ID из HTTP-заголовка или JSON клиента.
        public Guid? UserId { get; set; }
    }

    // Вместо проверки реального токена тест создаёт заранее выбранную identity.
    // Это позволяет проверить работу middleware и HttpCurrentUser без настоящего issuer и ключей JWT.
    // Такой обработчик нельзя регистрировать в рабочем приложении.
    private sealed class TestAuthenticationHandler(
        IOptionsMonitor<TestAuthenticationOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<TestAuthenticationOptions>(options, logger, encoder)
    {
        // ASP.NET вызывает схему на этапе UseAuthentication, до входа в controller.
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            // NoResult оставит запрос анонимным; затем ICurrentUser вернёт ожидаемый отказ.
            if (Options.UserId is not { } id)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            // AuthenticationType равен имени схемы: поэтому HttpCurrentUser увидит identity как подтверждённую.
            var identity = new ClaimsIdentity([new Claim("sub", id.ToString())], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    // Provider-заглушка без сети: запоминает ключ, выдаёт условную ссылку или моделирует отказ.
    // Так тесты проверяют backend flow, не требуя MinIO/AIStor. Настоящие S3-операции проверяются отдельно.
    private sealed class StubStorage : IObjectStorage
    {
        private int _metadataCalls;

        // Срок задаёт provider, а не controller: в ответ он должен попасть без изменения.
        public DateTime ExpiresAtUtc { get; } = DateTime.UtcNow.AddMinutes(15);

        // Помогает доказать отсутствие внешнего действия при ранней ошибке запроса.
        public int PresignCalls { get; private set; }

        // Сохраняем переданный сервером ключ для сравнения с БД и URL.
        public StorageKey? SignedKey { get; private set; }

        // Включает технический отказ presigning для отдельного теста.
        public bool FailPresigning { get; init; }

        public Exception? PresignException { get; init; }

        // Данные будущего PUT и наблюдаемый вызов чтения метаданных для проверки completion.
        public ObjectMetadata? StoredMetadata { get; set; }

        public bool FailReadingMetadata { get; init; }

        public int MetadataCalls => _metadataCalls;

        public Func<CancellationToken, Task>? BeforeReadingMetadata { get; init; }

        public StorageKey? LastMetadataKey { get; private set; }

        public int DownloadCalls { get; private set; }

        // Приложение вызывает проверку bucket при старте. Здесь сразу возвращаем успех, не создавая реальный bucket.
        public Task<UnitResult<Error>> EnsureBucketAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success<Error>());

        // Условный URL включает полученный ключ, а headers содержат MIME и дополнительный обязательный заголовок.
        // Подпись test не является настоящей: по этой ссылке нельзя проверить реальную загрузку файла.
        public Task<Result<PresignedRequest, Error>> PresignPutAsync(
            StorageKey key, MimeType contentType, CancellationToken cancellationToken)
        {
            PresignCalls++;
            SignedKey = key;
            if (PresignException is not null)
            {
                throw PresignException;
            }

            return Task.FromResult<Result<PresignedRequest, Error>>(FailPresigning
                ? StorageErrors.Unavailable()
                : new PresignedRequest(
                    new Uri($"https://storage.example/files/{key.Value}?signature=test"), ExpiresAtUtc, new Dictionary<string, string>
                    {
                        ["Content-Type"] = contentType.Value,
                        ["x-amz-meta-test"] = "required",
                    }));
        }

        public Task<Result<PresignedRequest, Error>> PresignGetAsync(
            StorageKey key, CancellationToken cancellationToken)
        {
            DownloadCalls++;
            return Task.FromResult<Result<PresignedRequest, Error>>(new PresignedRequest(
                new Uri($"https://storage.example/files/{key.Value}?signature=get-{DownloadCalls}"),
                ExpiresAtUtc.AddMinutes(DownloadCalls),
                new Dictionary<string, string>()));
        }

        public async Task<Result<ObjectMetadata, Error>> GetMetadataAsync(
            StorageKey key, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _metadataCalls);
            LastMetadataKey = key;
            if (BeforeReadingMetadata is not null)
            {
                await BeforeReadingMetadata(cancellationToken);
            }

            if (FailReadingMetadata)
            {
                return StorageErrors.Unavailable();
            }

            return StoredMetadata is null ? StorageErrors.ObjectNotFound(key) : StoredMetadata;
        }

        public Task<UnitResult<Error>> DeleteAsync(StorageKey key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}