using SharedKernel;

namespace FileService.Core.Files;

/// <summary>
/// Общие ошибки application-слоя для авторизации, доступа и сохранения.
/// Код ошибки стабилен и пригоден для обработки клиентом; текст предназначен человеку.
/// Здесь создаются значения Error, а не выбрасываются исключения.
/// </summary>
public static class FileApplicationErrors
{
    /// <summary>
    /// У запроса нет аутентифицированного пользователя. HTTP-слой должен ответить 401.
    /// </summary>
    public static Error AuthenticationRequired() =>
        Error.Authentication("file.authentication.required", "Требуется аутентификация.");

    /// <summary>
    /// Пользователь аутентифицирован, но claims не дают одного непустого UUID автора.
    /// </summary>
    public static Error InvalidIdentity() =>
        Error.Authentication("file.identity.invalid", "Не удалось определить идентификатор пользователя.");

    /// <summary>
    /// Единый ответ для отсутствующего, чужого и удалённого файла: не раскрываем чужую metadata.
    /// </summary>
    public static Error NotFound() =>
        Error.NotFound("file.not_found", "Файл не найден.");

    /// <summary>
    /// Запись файла существует, но по её ключу пока нет объекта в хранилище.
    /// </summary>
    public static Error UploadNotFound() =>
        Error.Conflict("file.upload.not_found", "Загруженный объект не найден в хранилище.");

    /// <summary>
    /// Файл принадлежит пользователю, но скачивание доступно только после подтверждения загрузки.
    /// </summary>
    public static Error NotReady() =>
        Error.Conflict("file.not_ready", "Файл ещё не готов к скачиванию.");

    /// <summary>
    /// Другой запрос уже изменил Version агрегата. Старые изменения нельзя молча записать поверх новых.
    /// </summary>
    public static Error ConcurrentUpdate() =>
        Error.Conflict("file.concurrent_update", "Файл был изменён другим запросом.");

    /// <summary>
    /// Сохранение нарушило уникальность записи, например попыталось повторно занять storage key.
    /// </summary>
    public static Error PersistenceConflict() =>
        Error.Conflict("file.persistence_conflict", "Данные файла конфликтуют с существующей записью.");

    /// <summary>
    /// Инфраструктура не смогла прочитать БД. Клиенту не выдаются SQL, stack trace или connection string.
    /// </summary>
    public static Error ReadFailed() =>
        Error.Failure("file.persistence.read_failed", "Не удалось прочитать данные файла.");

    /// <summary>
    /// Инфраструктура не смогла сохранить изменения. Это техническая ошибка, а не нарушение FilePolicy.
    /// </summary>
    public static Error SaveFailed() =>
        Error.Failure("file.persistence.save_failed", "Не удалось сохранить данные файла.");
}