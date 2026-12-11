using FileService.Contracts.Files;
using FileService.Core.Files.InitiateUpload;
using Microsoft.AspNetCore.Mvc;
using Shared.Framework;
using Shared.Framework.EndpointResults;

namespace FileService.Web.Controllers;

/// <summary>
/// HTTP-вход в сценарии File Service. Controller разбирает запрос и отдаёт ответ,
/// а бизнес-последовательность выполняет InitiateUploadHandler.
/// ApiController включает стандартную обработку тела запроса MVC, Route задаёт общий префикс.
/// </summary>
[ApiController]
[Route("api/files")]
public sealed class FilesController : ControllerBase
{
    /// <summary>
    /// POST /api/files/uploads регистрирует metadata и возвращает инструкцию прямого PUT в storage.
    /// Consumes разрешает только application/json: здесь нет IFormFile, multipart или потока байтов.
    /// ProducesResponseType описывает формы ответов для документации OpenAPI.
    /// </summary>
    /// <param name="handler">MVC получает обработчик из DI, а не создаёт его вручную.</param>
    /// <param name="request">DTO из JSON-тела. В нём нет доверенных полей автора или storage key.</param>
    /// <param name="cancellationToken">ASP.NET передаёт отмену текущего HTTP-запроса.</param>
    /// <remarks>
    /// Бизнес-ошибки обработчик возвращает как Result/Error; HTTP-слой упаковывает их в общий envelope.
    /// Envelope — стандартная JSON-обёртка сервиса с результатом, списком ошибок и признаком IsError.
    /// </remarks>
    [HttpPost("uploads")]
    [Consumes("application/json")]
    [ProducesResponseType<Envelope>(StatusCodes.Status200OK)]
    [ProducesResponseType<Envelope>(StatusCodes.Status401Unauthorized)]
    public async Task<IResult> InitiateUpload(
        [FromServices] InitiateUploadHandler handler,
        [FromBody] InitiateUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        // Тонкий controller: вся регистрация, генерация ключа, presigning и сохранение находятся в Core.
        var result = await handler.Handle(request, cancellationToken);
        return (EndpointResult<InitiateUploadResponse>)result;
    }
}