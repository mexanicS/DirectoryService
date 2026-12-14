using System.Text.Json.Serialization;

namespace FileService.Contracts.Files;

/// <summary>
/// Публичные категории простого сценарий загрузки. Отдельный enum сохраняет независимость Contracts от Domain.
/// Числа совпадают с FS-1: фабрика использует это соответствие при преобразовании в доменную категорию.
/// </summary>
/// <remarks>
/// Конвертер записывает в JSON строки IMAGE и DOCUMENT, удобные для фронтенда.
/// Числовой ввод он тоже допускает, поэтому фабрика отдельно вызывает Enum.IsDefined.
/// VIDEO с кодом 3 здесь отсутствует намеренно.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<FileKind>))]
public enum FileKind
{
    /// <summary>
    /// Изображение. Разрешённый MIME и размер дополнительно зависят от назначения.
    /// </summary>
    IMAGE = 1,

    /// <summary>
    /// Документ, например PDF. Конкретный формат всё равно проверяет FilePolicy.
    /// </summary>
    DOCUMENT = 2,
}