using FileService.Core.Files;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Shared.Framework;
using SharedKernel;

namespace FileService.Web;

internal static class FileApiErrorResponses
{
    public static void ConfigureMvc(ApiBehaviorOptions options)
    {
        // Ошибки чтения JSON и проверки DTO возникают до вызова контроллера.
        options.InvalidModelStateResponseFactory = context =>
        {
            var errors =
                from entry in context.ModelState
                where entry.Value is not null
                from error in entry.Value.Errors
                select Error.Validation(
                    "file.request.invalid",
                    string.IsNullOrWhiteSpace(error.ErrorMessage) ? "Некорректное значение в запросе." : error.ErrorMessage,
                    string.IsNullOrEmpty(entry.Key) ? null : entry.Key);

            return new JsonResult(Envelope.Error(new Errors(errors)))
            {
                StatusCode = StatusCodes.Status400BadRequest,
            };
        };

        // Статусы без тела обработает UseStatusCodePages с тем же форматом JSON.
        options.SuppressMapClientErrors = true;
    }

    public static void Use(IApplicationBuilder app)
    {
        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            StatusCodeSelector = exception => exception is BadHttpRequestException badRequest
                ? badRequest.StatusCode
                : StatusCodes.Status500InternalServerError,
            ExceptionHandler = WriteEnvelopeAsync,
            SuppressDiagnosticsCallback = _ => false,
        });

        // Добавляем тело к ответам маршрутизации и MVC. Готовые envelope сохраняются как есть.
        app.UseStatusCodePages(context => WriteEnvelopeAsync(context.HttpContext));
    }

    private static Task WriteEnvelopeAsync(HttpContext context)
    {
        var error = context.Response.StatusCode switch
        {
            StatusCodes.Status400BadRequest =>
                Error.Validation("file.request.invalid", "Некорректный запрос."),
            StatusCodes.Status401Unauthorized => FileApplicationErrors.AuthenticationRequired(),
            StatusCodes.Status403Forbidden =>
                Error.Authorization("file.request.forbidden", "Доступ к операции запрещён."),
            StatusCodes.Status404NotFound =>
                Error.NotFound("file.route.not_found", "Маршрут API файлов не найден."),
            StatusCodes.Status405MethodNotAllowed =>
                Error.Validation("file.method.not_allowed", "Этот HTTP-метод для маршрута недоступен."),
            StatusCodes.Status413PayloadTooLarge =>
                Error.Validation("file.request.too_large", "Превышен допустимый размер тела запроса."),
            StatusCodes.Status415UnsupportedMediaType =>
                Error.Validation("file.request.unsupported_media_type", "Для тела запроса требуется application/json."),
            >= StatusCodes.Status500InternalServerError =>
                Error.Failure("file.internal_error", "File Service не смог обработать запрос."),
            _ => Error.Validation("file.request.rejected", "Запрос отклонён."),
        };

        return context.Response.WriteAsJsonAsync(Envelope.Error(error.ToErrors()), context.RequestAborted);
    }
}