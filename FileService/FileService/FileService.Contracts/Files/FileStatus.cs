using System.Text.Json.Serialization;

namespace FileService.Contracts.Files;

/// <summary>
/// Публичное представление жизненного цикла asset-а из FS-1.
/// Asset — запись о файле и его состоянии; она может существовать раньше самого объекта в storage.
/// </summary>
/// <remarks>
/// Коды совпадают с доменом. JSON-конвертер передаёт понятные имена статусов.
/// В текущем API инициация возвращает UPLOADING. Остальные статусы нужны общему контракту жизненного цикла.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<FileStatus>))]
public enum FileStatus
{
    /// <summary>
    /// Metadata проверена, но место в хранилище ещё не зарезервировано.
    /// </summary>
    AWAITING_UPLOAD = 1,

    /// <summary>
    /// Ключ зарезервирован; браузер ещё может не начать загрузку. Факт наличия объекта не подтверждён.
    /// </summary>
    UPLOADING = 2,

    /// <summary>
    /// Данные объекта подтверждены, но операция MarkReady ещё не выполнена.
    /// </summary>
    UPLOADED = 3,

    /// <summary>
    /// Файл прошёл необходимые проверки и может участвовать в выдаче content URL.
    /// </summary>
    READY = 4,

    /// <summary>
    /// Попытка завершена ошибкой. Для новой загрузки создаётся новый asset.
    /// </summary>
    FAILED = 5,

    /// <summary>
    /// Логически удалённый asset. Сам объект ещё может храниться до отдельной физической очистки.
    /// </summary>
    DELETED = 6,
}