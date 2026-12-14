using System.Security.Claims;
using FileService.Web.Authentication;
using Microsoft.AspNetCore.Http;
using SharedKernel;

namespace FileService.UnitTests.Authentication;

/// <summary>
/// Unit-тесты адаптера claims: проверяют только извлечение пользователя из уже готового HttpContext.
/// Unit-тест работает в памяти: JWT не проверяется, веб-сервер и БД не запускаются.
/// Fact — один сценарий, Theory запускает сценарий для каждого набора InlineData.
/// </summary>
public class HttpCurrentUserTests
{
    /// <summary>
    /// Вне HTTP-запроса HttpContext может отсутствовать. Ожидаем AuthenticationRequired, а не NullReferenceException.
    /// </summary>
    [Fact]
    public void MissingContext_ReturnsAuthenticationError()
    {
        var result = new HttpCurrentUser(new HttpContextAccessor()).GetUploaderId();

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.AUTHENTICATION, result.Error.Type);
        Assert.Equal("file.authentication.required", result.Error.Code);
    }

    /// <summary>
    /// Одного claim sub недостаточно: identity без AuthenticationType остаётся анонимной.
    /// Проверяем, что такой ID нельзя использовать как автора.
    /// </summary>
    [Fact]
    public void AnonymousIdentity_CannotSupplyUploader()
    {
        var identity = new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString())]);

        var result = CurrentUser(identity).GetUploaderId();

        Assert.True(result.IsFailure);
        Assert.Equal("file.authentication.required", result.Error.Code);
    }

    /// <summary>
    /// Проверяем оба поддерживаемых имени claims: исходный sub и NameIdentifier.
    /// Строка test в ClaimsIdentity делает удостоверение аутентифицированным только для этой проверки в памяти.
    /// </summary>
    /// <param name="claimType">Имя claim из InlineData, в котором тест разместит непустой UUID.</param>
    [Theory]
    [InlineData("sub")]
    [InlineData(ClaimTypes.NameIdentifier)]
    public void AuthenticatedIdentifier_IsReadFromSupportedClaim(string claimType)
    {
        var id = Guid.NewGuid();
        var identity = new ClaimsIdentity([new Claim(claimType, id.ToString())], "test");

        var result = CurrentUser(identity).GetUploaderId();

        Assert.True(result.IsSuccess);
        Assert.Equal(id, result.Value.Value);
    }

    /// <summary>
    /// Подтверждённая identity без ID не позволяет назначить владельца: ожидаем InvalidIdentity.
    /// </summary>
    [Fact]
    public void MissingIdentifier_ReturnsAuthenticationError()
    {
        var result = CurrentUser(new ClaimsIdentity("test")).GetUploaderId();

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.AUTHENTICATION, result.Error.Type);
        Assert.Equal("file.identity.invalid", result.Error.Code);
    }

    /// <summary>
    /// Пустая строка, не-UUID и Guid.Empty должны возвращаться как Error.Authentication без обычного исключения.
    /// </summary>
    /// <param name="identifier">Невалидное значение claim, передаваемое каждым набором InlineData.</param>
    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void InvalidIdentifier_ReturnsAuthenticationError(string identifier)
    {
        var result = CurrentUser(new ClaimsIdentity([new Claim("sub", identifier)], "test"))
            .GetUploaderId();

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.AUTHENTICATION, result.Error.Type);
        Assert.Equal("file.identity.invalid", result.Error.Code);
    }

    /// <summary>
    /// Один UUID может быть записан с дефисами или без них.
    /// Сравниваем значения Guid, поэтому разные записи одного ID не считаются конфликтом.
    /// </summary>
    [Fact]
    public void EquivalentMappedAndUnmappedClaims_AreAccepted()
    {
        var id = Guid.NewGuid();
        var result = CurrentUser(new ClaimsIdentity(
            [new Claim("sub", id.ToString("D")), new Claim(ClaimTypes.NameIdentifier, id.ToString("N"))],
            "test")).GetUploaderId();

        Assert.True(result.IsSuccess);
        Assert.Equal(id, result.Value.Value);
    }

    /// <summary>
    /// Два разных автора в подтверждённых claims недопустимы.
    /// Проверяем конфликт и внутри одной identity, и между двумя: нельзя молча выбрать один ID.
    /// </summary>
    /// <param name="separateIdentities">true размещает claims в разных identities; false — в одной.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConflictingAuthenticatedIdentifiers_AreRejected(bool separateIdentities)
    {
        var first = new Claim("sub", Guid.NewGuid().ToString());
        var second = new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString());
        var user = separateIdentities
            ? CurrentUser(new ClaimsIdentity([first], "test"), new ClaimsIdentity([second], "other"))
            : CurrentUser(new ClaimsIdentity([first, second], "test"));

        var result = user.GetUploaderId();

        Assert.True(result.IsFailure);
        Assert.Equal("file.identity.invalid", result.Error.Code);
    }

    /// <summary>
    /// У principal могут одновременно быть анонимная и подтверждённая identities.
    /// ID анонимной identity не должен ни заменить автора, ни создать ложный конфликт с подтверждённым ID.
    /// </summary>
    [Fact]
    public void ClaimsFromAnonymousIdentity_AreIgnored()
    {
        var owner = Guid.NewGuid();
        var user = CurrentUser(
            new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString())]),
            new ClaimsIdentity([new Claim("sub", owner.ToString())], "test"));

        var result = user.GetUploaderId();

        Assert.True(result.IsSuccess);
        Assert.Equal(owner, result.Value.Value);
    }

    // Создаём минимальный HttpContext и помещаем в него identities, нужные конкретному тесту.
    // Так проверяется реальный HttpCurrentUser без запуска HTTP-конвейера и чтения токенов.
    private static HttpCurrentUser CurrentUser(params ClaimsIdentity[] identities) =>
        new(new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identities) },
        });
}