using System.Text.Json.Serialization;

namespace FileService.Contracts.Files;

/// <summary>
/// Бизнес-назначение файла: отвечает на вопрос, для чего его загружают.
/// Оно отличается от категории: изображение может быть и аватаром, и обложкой.
/// </summary>
/// <remarks>
/// Числовые коды закреплены в FS-1 и не должны меняться при перестановке строк.
/// Код 5 принадлежит LESSON_VIDEO и пропущен, потому что этот endpoint не принимает видео.
/// JSON обычно содержит имя enum; фабрика также проверяет допустимость числовых значений.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<FileUsageType>))]
public enum FileUsageType
{
    /// <summary>
    /// Аватар пользователя: политика разрешает только поддерживаемые изображения.
    /// </summary>
    AVATAR = 1,

    /// <summary>
    /// Обложка курса с собственным ограничением размера из FilePolicy.
    /// </summary>
    COURSE_COVER = 2,

    /// <summary>
    /// Изображение, вставляемое в Markdown-текст.
    /// </summary>
    MARKDOWN_IMAGE = 3,

    /// <summary>
    /// Документ-вложение, например PDF или текстовый файл.
    /// </summary>
    ATTACHMENT = 4,

    /// <summary>
    /// Изображение-превью. Это назначение файла, а не запуск автоматической генерации превью.
    /// </summary>
    PREVIEW = 6,
}