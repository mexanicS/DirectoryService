using CSharpFunctionalExtensions;
using FileService.Contracts.Files;
using FileService.Core.Files.InitiateUpload;
using FileService.Domain.MediaAssets;
using SharedKernel;

namespace FileService.UnitTests.Files;

/// <summary>
/// Проверки границы DTO и домена: фабрика должна преобразовать вход и применить правила FS-1.
/// БД, storage и аутентификации здесь нет; тест напрямую передаёт уже проверенный UploaderId.
/// Общие доменные правила не переписываются в тестовой фабрике.
/// </summary>
public class UploadRequestFactoryTests
{
    /// <summary>
    /// Каждое поддерживаемое назначение должно попасть в правильную доменную категорию и UsageType.
    /// Это защищает явное соответствие числовых кодов Contracts и Domain.
    /// with создаёт копию record-запроса с заменой полей, не меняя исходный шаблон.
    /// </summary>
    /// <param name="kind">Категория API из InlineData.</param>
    /// <param name="usage">Назначение API из InlineData.</param>
    /// <param name="mime">Разрешённый для этой пары MIME.</param>
    /// <param name="expectedKind">Ожидаемая доменная категория.</param>
    /// <param name="expectedUsage">Ожидаемое доменное назначение.</param>
    [Theory]
    [InlineData(FileKind.IMAGE, FileUsageType.AVATAR, "image/png", MediaKind.IMAGE, UsageType.AVATAR)]
    [InlineData(FileKind.IMAGE, FileUsageType.COURSE_COVER, "image/jpeg", MediaKind.IMAGE, UsageType.COURSE_COVER)]
    [InlineData(FileKind.IMAGE, FileUsageType.MARKDOWN_IMAGE, "image/webp", MediaKind.IMAGE, UsageType.MARKDOWN_IMAGE)]
    [InlineData(FileKind.DOCUMENT, FileUsageType.ATTACHMENT, "application/pdf", MediaKind.DOCUMENT, UsageType.ATTACHMENT)]
    [InlineData(FileKind.IMAGE, FileUsageType.PREVIEW, "image/png", MediaKind.IMAGE, UsageType.PREVIEW)]
    public void SupportedContractValues_MapToFs1(
        FileKind kind, FileUsageType usage, string mime, MediaKind expectedKind, UsageType expectedUsage)
    {
        var request = Request() with { Kind = kind, UsageType = usage, ContentType = mime };

        var result = Create(request);

        Assert.True(result.IsSuccess);
        Assert.Equal(expectedKind, result.Value.Kind);
        Assert.Equal(expectedUsage, result.Value.UsageType);
    }

    /// <summary>
    /// Проверяем 0, неизвестные числа и коды видео: числовой JSON не должен обходить ограничения простого flow.
    /// </summary>
    /// <param name="kind">Числовой код категории, который специально приводится к enum.</param>
    /// <param name="usage">Числовой код назначения для этой проверки.</param>
    /// <param name="code">Ожидаемый стабильный код ошибки.</param>
    [Theory]
    [InlineData(0, 1, "file.kind.invalid")]
    [InlineData(3, 5, "file.kind.invalid")]
    [InlineData(1, 0, "file.usage.invalid")]
    [InlineData(1, 5, "file.usage.invalid")]
    [InlineData(99, 99, "file.kind.invalid")]
    public void UnsupportedEnumValues_AreRejectedBeforeDomainMapping(int kind, int usage, string code)
    {
        var result = Create(Request() with
        {
            Kind = (FileKind)kind,
            UsageType = (FileUsageType)usage,
        });

        Assert.True(result.IsFailure);
        Assert.Equal(code, result.Error.Code);
    }

    /// <summary>
    /// Фабрики VO приводят MIME и тип сущности к каноническому виду, убирают внешние пробелы имени.
    /// Регистр и Unicode отображаемого имени сохраняются: это имя для человека, а не storage key.
    /// </summary>
    [Fact]
    public void Values_AreCanonicalizedByDomainFactories()
    {
        var request = Request() with
        {
            FileName = "  Аватар.PNG  ",
            ContentType = " IMAGE/PNG ",
            DraftId = null,
            EntityReference = new EntityReferenceDto(" USER ", Guid.NewGuid()),
        };

        var result = Create(request);

        Assert.True(result.IsSuccess);
        Assert.Equal("Аватар.PNG", result.Value.OriginalFileName.Value);
        Assert.Equal("image/png", result.Value.ContentType.Value);
        Assert.Equal("user", result.Value.EntityReference!.Type);
        Assert.Null(result.Value.DraftId);
    }

    /// <summary>
    /// Нельзя создать файл без привязки и нельзя одновременно указать черновик и сущность.
    /// Ожидаем file.binding.invalid от агрегата, а не отдельную несовместимую копию правила.
    /// </summary>
    /// <param name="bothPresent">true задаёт обе привязки; false не задаёт ни одной.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExactlyOneBinding_IsRequired(bool bothPresent)
    {
        var request = Request() with
        {
            DraftId = bothPresent ? Guid.NewGuid() : null,
            EntityReference = bothPresent ? new EntityReferenceDto("user", Guid.NewGuid()) : null,
        };

        var result = Create(request);

        Assert.True(result.IsFailure);
        Assert.Equal("file.binding.invalid", result.Error.Code);
    }

    /// <summary>
    /// Подставляем намеренно строгую политику: максимум аватара 10 байт.
    /// Запрос на 11 байт должен отклониться, даже если политика по умолчанию позволила бы больше.
    /// </summary>
    [Fact]
    public void ConfiguredPolicy_IsAppliedInsteadOfHardcodedLimits()
    {
        var policy = FilePolicy.Create(maxAvatarSize: 10).Value;

        var result = Create(Request() with { SizeBytes = 11 }, policy);

        Assert.True(result.IsFailure);
        Assert.Equal("file.size_exceeded", result.Error.Code);
    }

    /// <summary>
    /// Имя с путём не является допустимым FileName.
    /// Проверяем, что ошибка VO проходит через Result с исходным кодом, а не выбрасывается.
    /// </summary>
    [Fact]
    public void DomainValidationError_IsReturnedWithoutException()
    {
        var result = Create(Request() with { FileName = "../avatar.png" });

        Assert.True(result.IsFailure);
        Assert.Equal("file.name.invalid", result.Error.Code);
    }

    /// <summary>
    /// Наличие значения Guid ещё не означает корректный ID: Guid.Empty должен быть отклонён.
    /// </summary>
    [Fact]
    public void EmptyDraftIdentifier_IsRejected()
    {
        var result = Create(Request() with { DraftId = Guid.Empty });

        Assert.True(result.IsFailure);
        Assert.Equal("file.draft_id.empty", result.Error.Code);
    }

    /// <summary>
    /// Фабрика безопасна и при прямом вызове с null вне MVC: возвращает неуспешный Result.
    /// </summary>
    [Fact]
    public void MissingRequest_ReturnsAnError()
    {
        Assert.True(Create(null).IsFailure);
    }

    // Убираем повтор настройки из тестов: даём фабрике валидного автора и UTC-время.
    // Параметр policy позволяет конкретному тесту заменить правила без изменения production-кода.
    private static Result<MediaAsset, Error> Create(
        InitiateUploadRequest? request, FilePolicy? policy = null) =>
        new UploadRequestFactory(policy ?? FilePolicy.Default).Create(
            request, UploaderId.Create(Guid.NewGuid()).Value, DateTime.UtcNow);

    // Базовый валидный запрос. Каждый тест меняет только поле, поведение которого проверяет.
    private static InitiateUploadRequest Request() =>
        new("avatar.png", "image/png", 100, FileKind.IMAGE, FileUsageType.AVATAR, Guid.NewGuid());
}