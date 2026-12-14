using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FileService.Core.ObjectStorage;
using FileService.Domain.MediaAssets;
using FileService.Domain.StorageReferences;
using Microsoft.Extensions.DependencyInjection;

namespace FileService.IntegrationTests;

[Trait("Category", "S3")]
public class S3ObjectStorageTests(MinioFixture fixture) : IClassFixture<MinioFixture>
{
    [Fact]
    public async Task StorageFlow_UsesPresignedUrlsReadsMetadataAndDeletesIdempotently()
    {
        var options = fixture.CreateOptions();
        using var services = fixture.CreateServices(options);
        var storage = services.GetRequiredService<IObjectStorage>();
        Assert.True((await storage.EnsureBucketAsync(default)).IsSuccess);
        Assert.True((await storage.EnsureBucketAsync(default)).IsSuccess);
        var key = StorageKeyGenerator.CreateOriginal(MediaAssetId.New()).Value;
        var mime = MimeType.Create("text/plain").Value;
        var bytes = Encoding.UTF8.GetBytes("FileService S3 integration test");
        using var http = new HttpClient();

        var upload = await storage.PresignPutAsync(key, mime, default);
        Assert.True(upload.IsSuccess);
        Assert.Equal(new Uri(options.PublicEndpoint).Host, upload.Value.Url.Host);
        Assert.Equal(new Uri(options.PublicEndpoint).Port, upload.Value.Url.Port);
        Assert.Equal("text/plain", upload.Value.RequiredHeaders["Content-Type"]);
        var expiresPart = upload.Value.Url.Query.TrimStart('?').Split('&')
            .Single(part => part.StartsWith("X-Amz-Expires=", StringComparison.Ordinal));
        var expiresSeconds = int.Parse(expiresPart.Split('=')[1], CultureInfo.InvariantCulture);
        Assert.InRange(expiresSeconds, 898, 900);
        Assert.Equal(DateTimeKind.Utc, upload.Value.ExpiresAtUtc.Kind);
        using var put = CreatePutRequest(upload.Value, bytes);
        using var uploadResponse = await http.SendAsync(put);
        uploadResponse.EnsureSuccessStatusCode();
        var metadata = await storage.GetMetadataAsync(key, default);
        Assert.True(metadata.IsSuccess);
        Assert.Equal(bytes.LongLength, metadata.Value.Size);
        Assert.Equal("text/plain", metadata.Value.ContentType);
        Assert.False(string.IsNullOrWhiteSpace(metadata.Value.ETag));

        var download = await storage.PresignGetAsync(key, default);
        Assert.True(download.IsSuccess);
        Assert.Equal(upload.Value.Url.Host, download.Value.Url.Host);
        Assert.Equal(bytes, await http.GetByteArrayAsync(download.Value.Url));
        Assert.True((await storage.DeleteAsync(key, default)).IsSuccess);
        Assert.True((await storage.DeleteAsync(key, default)).IsSuccess);
        var missing = await storage.GetMetadataAsync(key, default);
        Assert.True(missing.IsFailure);
        Assert.Equal("storage.object.not_found", missing.Error.Code);
    }

    [Theory]
    [InlineData("application/pdf", HttpStatusCode.Forbidden)]
    [InlineData(null, HttpStatusCode.BadRequest)]
    public async Task PresignedPut_RejectsMissingOrDifferentContentType(string? contentType, HttpStatusCode expectedStatus)
    {
        var options = fixture.CreateOptions();
        using var services = fixture.CreateServices(options);
        var storage = services.GetRequiredService<IObjectStorage>();
        Assert.True((await storage.EnsureBucketAsync(default)).IsSuccess);
        var key = StorageKeyGenerator.CreateOriginal(MediaAssetId.New()).Value;
        var upload = await storage.PresignPutAsync(key, MimeType.Create("text/plain").Value, default);
        Assert.True(upload.IsSuccess);
        using var http = new HttpClient();
        using var put = CreatePutRequest(upload.Value, [1, 2, 3]);
        put.Content!.Headers.ContentType = contentType is null ? null : new MediaTypeHeaderValue(contentType);

        using var response = await http.SendAsync(put);

        Assert.Equal(expectedStatus, response.StatusCode);
        var metadata = await storage.GetMetadataAsync(key, default);
        Assert.True(metadata.IsFailure);
        Assert.Equal("storage.object.not_found", metadata.Error.Code);
    }

    [Fact]
    public async Task PresignedPut_AllowsCorsPreflightAndKeepsOriginalBytesAfterSecondPut()
    {
        using var services = fixture.CreateServices(fixture.CreateOptions());
        var storage = services.GetRequiredService<IObjectStorage>();
        Assert.True((await storage.EnsureBucketAsync(default)).IsSuccess);
        var key = StorageKeyGenerator.CreateOriginal(MediaAssetId.New()).Value;
        var upload = await storage.PresignPutAsync(key, MimeType.Create("text/plain").Value, default);
        Assert.True(upload.IsSuccess);
        Assert.Equal("*", upload.Value.RequiredHeaders["If-None-Match"]);

        // Заголовок должен входить в подпись, иначе клиент сможет снять условие записи.
        var query = upload.Value.Url.Query.Split('&');
        var signedHeaders = Uri.UnescapeDataString(Assert.Single(
            query, part => part.StartsWith("X-Amz-SignedHeaders=", StringComparison.Ordinal)));
        Assert.Contains("if-none-match", signedHeaders[(signedHeaders.IndexOf('=') + 1)..].Split(';'));

        using var http = new HttpClient();
        using var preflight = new HttpRequestMessage(HttpMethod.Options, upload.Value.Url);
        preflight.Headers.Add("Origin", MinioFixture.BrowserOrigin);
        preflight.Headers.Add("Access-Control-Request-Method", "PUT");
        preflight.Headers.Add("Access-Control-Request-Headers", "content-type,if-none-match");
        using var preflightResponse = await http.SendAsync(preflight);
        Assert.True(preflightResponse.IsSuccessStatusCode);
        Assert.Equal(
            MinioFixture.BrowserOrigin,
            Assert.Single(preflightResponse.Headers.GetValues("Access-Control-Allow-Origin")));
        var methods = CorsValues(preflightResponse, "Access-Control-Allow-Methods");
        var headers = CorsValues(preflightResponse, "Access-Control-Allow-Headers");
        Assert.True(methods.Contains("PUT") || methods.Contains("*"));
        Assert.True(headers.Contains("*") || (headers.Contains("content-type") && headers.Contains("if-none-match")));

        byte[] original = [1, 2, 3];
        using var first = CreatePutRequest(upload.Value, original);
        first.Headers.Add("Origin", MinioFixture.BrowserOrigin);
        using var firstResponse = await http.SendAsync(first);
        Assert.True(firstResponse.IsSuccessStatusCode);

        using var repeat = CreatePutRequest(upload.Value, [9, 8, 7]);
        repeat.Headers.Add("Origin", MinioFixture.BrowserOrigin);
        using var repeatedResponse = await http.SendAsync(repeat);
        Assert.Equal(HttpStatusCode.PreconditionFailed, repeatedResponse.StatusCode);
        Assert.Equal(
            MinioFixture.BrowserOrigin,
            Assert.Single(repeatedResponse.Headers.GetValues("Access-Control-Allow-Origin")));

        using var withoutCondition = CreatePutRequest(upload.Value, [5, 6, 7]);
        withoutCondition.Headers.Remove("If-None-Match");
        using var unsignedResponse = await http.SendAsync(withoutCondition);
        Assert.True(unsignedResponse.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden);

        var download = await storage.PresignGetAsync(key, default);
        Assert.True(download.IsSuccess);
        Assert.Equal(original, await http.GetByteArrayAsync(download.Value.Url));
    }

    [Fact]
    public async Task PresignedPut_RejectsChangedStorageKey()
    {
        using var services = fixture.CreateServices(fixture.CreateOptions());
        var storage = services.GetRequiredService<IObjectStorage>();
        Assert.True((await storage.EnsureBucketAsync(default)).IsSuccess);
        var key = StorageKeyGenerator.CreateOriginal(MediaAssetId.New()).Value;
        var upload = await storage.PresignPutAsync(key, MimeType.Create("text/plain").Value, default);
        Assert.True(upload.IsSuccess);
        var changedUrl = new UriBuilder(upload.Value.Url)
        {
            Path = upload.Value.Url.AbsolutePath + "-another-object",
        };
        using var http = new HttpClient();
        using var put = CreatePutRequest(upload.Value, [1, 2, 3]);
        put.RequestUri = changedUrl.Uri;

        using var response = await http.SendAsync(put);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task PresignedUrls_RejectRequestsAfterExpiration()
    {
        var options = fixture.CreateOptions();
        options.PresignedUrlTtl = TimeSpan.FromSeconds(5);
        using var services = fixture.CreateServices(options);
        var storage = services.GetRequiredService<IObjectStorage>();
        Assert.True((await storage.EnsureBucketAsync(default)).IsSuccess);
        var key = StorageKeyGenerator.CreateOriginal(MediaAssetId.New()).Value;
        var mime = MimeType.Create("text/plain").Value;
        var bytes = Encoding.UTF8.GetBytes("A short-lived signed URL");
        var upload = await storage.PresignPutAsync(key, mime, default);
        Assert.True(upload.IsSuccess);
        var emptyKey = StorageKeyGenerator.CreateOriginal(MediaAssetId.New()).Value;
        var unusedUpload = await storage.PresignPutAsync(emptyKey, mime, default);
        Assert.True(unusedUpload.IsSuccess);
        using var http = new HttpClient();
        using var put = CreatePutRequest(upload.Value, bytes);
        using var uploaded = await http.SendAsync(put);
        uploaded.EnsureSuccessStatusCode();
        var download = await storage.PresignGetAsync(key, default);
        Assert.True(download.IsSuccess);
        Assert.Equal(bytes, await http.GetByteArrayAsync(download.Value.Url));

        // Wait beyond the real signature lifetime, including its second-level precision.
        var delay = download.Value.ExpiresAtUtc - DateTime.UtcNow + TimeSpan.FromSeconds(2);
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay);
        }

        using var expiredPut = CreatePutRequest(unusedUpload.Value, [1, 2, 3]);
        using var expiredUpload = await http.SendAsync(expiredPut);
        using var expiredDownload = await http.GetAsync(download.Value.Url);
        Assert.Equal(HttpStatusCode.Forbidden, expiredUpload.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, expiredDownload.StatusCode);
        var absent = await storage.GetMetadataAsync(emptyKey, default);
        Assert.True(absent.IsFailure);
        Assert.Equal("storage.object.not_found", absent.Error.Code);
        var metadata = await storage.GetMetadataAsync(key, default);
        Assert.True(metadata.IsSuccess);
        Assert.Equal(bytes.LongLength, metadata.Value.Size);
    }

    [Fact]
    public async Task Delete_AlreadyMissingObject_IsSuccessful()
    {
        using var services = fixture.CreateServices(fixture.CreateOptions());
        var storage = services.GetRequiredService<IObjectStorage>();
        Assert.True((await storage.EnsureBucketAsync(default)).IsSuccess);

        var result = await storage.DeleteAsync(StorageKey.Create("originals/missing-object").Value, default);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task EnsureBucket_DoesNotCreateBucketWhenDisabled()
    {
        var options = fixture.CreateOptions();
        options.CreateBucketIfMissing = false;
        using var services = fixture.CreateServices(options);
        var storage = services.GetRequiredService<IObjectStorage>();

        var result = await storage.EnsureBucketAsync(default);

        Assert.True(result.IsFailure);
        Assert.Equal("storage.unavailable", result.Error.Code);
    }

    [Fact]
    public async Task EnsureBucket_InvalidCredentials_ReturnAccessDenied()
    {
        var options = fixture.CreateOptions();
        options.SecretKey = "incorrect-secret";
        using var services = fixture.CreateServices(options);
        var storage = services.GetRequiredService<IObjectStorage>();

        var result = await storage.EnsureBucketAsync(default);

        Assert.True(result.IsFailure);
        Assert.Equal("storage.access_denied", result.Error.Code);
    }

    [Fact]
    public async Task EnsureBucket_ConcurrentInitializations_AreSafe()
    {
        var options = fixture.CreateOptions();
        using var firstServices = fixture.CreateServices(options);
        using var secondServices = fixture.CreateServices(options);
        var first = firstServices.GetRequiredService<IObjectStorage>();
        var second = secondServices.GetRequiredService<IObjectStorage>();

        var results = await Task.WhenAll(first.EnsureBucketAsync(default), second.EnsureBucketAsync(default));

        Assert.All(results, result => Assert.True(result.IsSuccess));
    }

    [Fact]
    public async Task HealthCheck_DoesNotCreateMissingBucket()
    {
        using var services = fixture.CreateServices(fixture.CreateOptions());
        var healthChecks = services.GetRequiredService<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService>();

        var report = await healthChecks.CheckHealthAsync();

        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy, report.Status);
    }

    [Fact]
    public async Task Delete_MissingBucket_ReturnsStorageError()
    {
        using var services = fixture.CreateServices(fixture.CreateOptions());
        var storage = services.GetRequiredService<IObjectStorage>();

        var result = await storage.DeleteAsync(StorageKey.Create("originals/missing").Value, default);

        Assert.True(result.IsFailure);
        Assert.Equal("storage.unavailable", result.Error.Code);
    }

    [Fact]
    public async Task StorageOperations_RespectCallerCancellation()
    {
        using var services = fixture.CreateServices(fixture.CreateOptions());
        var storage = services.GetRequiredService<IObjectStorage>();
        var token = new CancellationToken(true);
        var key = StorageKey.Create("originals/cancelled").Value;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.EnsureBucketAsync(token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.PresignPutAsync(key, MimeType.Create("text/plain").Value, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.PresignGetAsync(key, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.GetMetadataAsync(key, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.DeleteAsync(key, token));
    }

    private static HashSet<string> CorsValues(HttpResponseMessage response, string name) =>
        response.Headers.GetValues(name)
            .SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static HttpRequestMessage CreatePutRequest(PresignedRequest upload, byte[] bytes)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, upload.Url)
        {
            Content = new ByteArrayContent(bytes),
        };

        // HttpClient хранит Content-Type у тела, а If-None-Match у самого запроса.
        foreach (var (name, value) in upload.RequiredHeaders)
        {
            if (!request.Headers.TryAddWithoutValidation(name, value))
            {
                request.Content.Headers.Add(name, value);
            }
        }

        return request;
    }
}