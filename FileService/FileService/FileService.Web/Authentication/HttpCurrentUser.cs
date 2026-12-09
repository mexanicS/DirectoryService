using System.Security.Claims;
using CSharpFunctionalExtensions;
using FileService.Core.Authentication;
using FileService.Core.Files;
using FileService.Domain.MediaAssets;
using SharedKernel;

namespace FileService.Web.Authentication;

/// <summary>
/// ASP.NET-адаптер ICurrentUser: извлекает автора из HttpContext.User.
/// Claim — пара «имя/значение» в удостоверении пользователя, например sub с его ID.
/// Здесь доверяют только identities, которые механизм аутентификации хоста уже отметил подтверждёнными.
/// </summary>
/// <remarks>
/// Класс не проверяет подпись JWT, пароль или заголовок Authorization. Это задача настроенной схемы хоста.
/// Одного наличия sub в JSON или произвольном заголовке недостаточно для доступа.
/// Поддерживаются sub и его распространённое отображение ClaimTypes.NameIdentifier.
/// </remarks>
public sealed class HttpCurrentUser(IHttpContextAccessor httpContextAccessor) : ICurrentUser
{
    /// <summary>
    /// Находит один однозначный непустой UUID среди аутентифицированных identities.
    /// Нет подтверждённой identity — AuthenticationRequired; нет однозначного ID — InvalidIdentity.
    /// Обе ситуации выражаются через Error.Authentication, а не через обычное исключение.
    /// </summary>
    public Result<UploaderId, Error> GetUploaderId()
    {
        // Accessor даёт контекст именно текущего HTTP-запроса. Вне запроса контекста может не быть.
        // У principal может быть несколько identities. Анонимные исключаем, даже если у них есть похожие claims.
        var identities = httpContextAccessor.HttpContext?.User.Identities
            .Where(identity => identity.IsAuthenticated)
            .ToArray();

        // Без подтверждённой identity нельзя назначать пользователя по догадке или данным клиента.
        if (identities is null || identities.Length == 0)
        {
            return FileApplicationErrors.AuthenticationRequired();
        }

        // null означает, что ID ещё не найден.
        // Просматриваем оба поддерживаемых имени claims у всех подтверждённых identities.
        Guid? userId = null;
        foreach (var claim in identities.SelectMany(identity =>
                     identity.FindAll("sub").Concat(identity.FindAll(ClaimTypes.NameIdentifier))))
        {
            // TryParse не выбрасывает исключение на неправильной строке; Guid.Empty тоже запрещён.
            // Если ID уже встретился, следующий должен означать тот же UUID.
            // При конфликте не выбираем первый или последний claim: это могло бы назначить неверного владельца.
            if (!Guid.TryParse(claim.Value, out var value) || value == Guid.Empty ||
                (userId is not null && userId != value))
            {
                return FileApplicationErrors.InvalidIdentity();
            }

            userId = value;
        }

        // Одинаковые UUID в разных текстовых форматах допустимы: сравнивались уже значения Guid.
        // Финальная фабрика UploaderId создаёт доменный тип. Если ID так и не нашёлся, возвращаем ошибку.
        return userId is { } id
            ? UploaderId.Create(id)
            : FileApplicationErrors.InvalidIdentity();
    }
}