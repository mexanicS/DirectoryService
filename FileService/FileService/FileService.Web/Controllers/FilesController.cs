using FileService.Contracts.Files;
using FileService.Core.Files.CompleteUpload;
using FileService.Core.Files.GetFile;
using FileService.Core.Files.InitiateUpload;
using Microsoft.AspNetCore.Mvc;
using Shared.Framework;
using Shared.Framework.EndpointResults;
using SharedKernel;

namespace FileService.Web.Controllers;

/// <summary>
/// HTTP-вход в сценарии File Service. Controller разбирает запрос и отдаёт ответ,
/// а сценарии загрузки выполняют обработчики из Core.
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
    [ProducesResponseType<Envelope>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<Envelope>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<Envelope>(StatusCodes.Status415UnsupportedMediaType)]
    [ProducesResponseType<Envelope>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IResult> InitiateUpload(
        [FromServices] InitiateUploadHandler handler,
        [FromBody] InitiateUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        // Тонкий controller: вся регистрация, генерация ключа, presigning и сохранение находятся в Core.
        var result = await handler.Handle(request, cancellationToken);
        return ToHttpResult(result);
    }

    /// <summary>
    /// Подтверждает загрузку по ID из маршрута и возвращает сохранённые метаданные.
    /// </summary>
    [HttpPost("{fileId:guid}/complete")]
    [ProducesResponseType<Envelope>(StatusCodes.Status200OK)]
    [ProducesResponseType<Envelope>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<Envelope>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<Envelope>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<Envelope>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<Envelope>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IResult> CompleteUpload(
        [FromRoute] Guid fileId,
        [FromServices] CompleteUploadHandler handler,
        CancellationToken cancellationToken = default)
    {
        var result = await handler.Handle(fileId, cancellationToken);
        return ToHttpResult(result);
    }

    /// <summary>
    /// Возвращает владельцу метаданные и временную GET-ссылку на подтверждённый файл.
    /// </summary>
    [HttpGet("{fileId:guid}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<Envelope>(StatusCodes.Status200OK)]
    [ProducesResponseType<Envelope>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<Envelope>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<Envelope>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<Envelope>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IResult> GetFile(
        [FromRoute] Guid fileId,
        [FromServices] GetFileHandler handler,
        CancellationToken cancellationToken = default)
    {
        var result = await handler.Handle(fileId, cancellationToken);
        return ToHttpResult(result);
    }

    private static IResult ToHttpResult<T>(CSharpFunctionalExtensions.Result<T, Error> result)
    {
        if (result.IsFailure)
        {
            // File Service уточняет HTTP-статусы двух ошибок. У всех маршрутов один формат envelope.
            var statusCode = result.Error.Code switch
            {
                "file.invalid_transition" => StatusCodes.Status409Conflict,
                "storage.unavailable" => StatusCodes.Status503ServiceUnavailable,
                _ => (int?)null,
            };

            if (statusCode is not null)
            {
                return Results.Json(Envelope.Error(result.Error.ToErrors()), statusCode: statusCode);
            }
        }

        return (EndpointResult<T>)result;
    }
}