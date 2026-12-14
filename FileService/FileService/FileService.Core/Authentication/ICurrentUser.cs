using CSharpFunctionalExtensions;
using FileService.Domain.MediaAssets;
using SharedKernel;

namespace FileService.Core.Authentication;

/// <summary>
/// Способ получить автора операции, не привязывая Core к ASP.NET и HttpContext.
/// В Web интерфейс реализует HttpCurrentUser, а в тестах — простая заглушка.
/// </summary>
public interface ICurrentUser
{
    /// <summary>
    /// Возвращает проверенный ID аутентифицированного пользователя или понятную ошибку.
    /// Result содержит либо Value при успехе, либо Error при отказе. Читать Value можно только после проверки успеха.
    /// Ожидаемое отсутствие пользователя не должно превращаться в обычное исключение.
    /// </summary>
    Result<UploaderId, Error> GetUploaderId();
}