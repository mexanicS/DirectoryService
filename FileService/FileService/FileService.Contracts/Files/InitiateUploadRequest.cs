namespace FileService.Contracts.Files;

/// <summary>
/// Данные, которыми браузер заявляет о файле перед загрузкой.
/// Здесь нет байтов: после регистрации браузер отправит их отдельным PUT-запросом в хранилище.
/// Все значения пока считаются заявленными клиентом; факт загрузки будет проверять completion.
/// </summary>
/// <param name="FileName">Исходное отображаемое имя. Из него нельзя строить путь в хранилище.</param>
/// <param name="ContentType">Заявленный MIME-тип, например image/png. MIME описывает формат, но не доказывает содержимое файла.</param>
/// <param name="SizeBytes">Заявленный размер в байтах. Максимум зависит от назначения и проверяется FilePolicy.</param>
/// <param name="Kind">Категория файла: изображение или документ. Видео не входит в простой сценарий.</param>
/// <param name="UsageType">Назначение: аватар, обложка, вложение и т. п. Оно определяет разрешённые MIME и размер.</param>
/// <param name="DraftId">ID черновика для временного файла. Знак ? разрешает null, когда выбран EntityReference.</param>
/// <param name="EntityReference">Привязка к существующей сущности. Нужно передать ровно одно: её или DraftId.</param>
/// <remarks>
/// Автор и ключ хранилища отсутствуют намеренно: автор берётся из аутентифицированных claims,
/// а ключ генерирует сервер. Клиент не может выбрать их через свойства этого DTO.
/// Фабрика преобразует простые строки и числа в доменные типы с проверкой правил.
/// record компактно объявляет свойства DTO; изменение копии через with используется, например, в тестах.
/// </remarks>
public sealed record InitiateUploadRequest(
    string FileName,
    string ContentType,
    long SizeBytes,
    FileKind Kind,
    FileUsageType UsageType,
    Guid? DraftId = null,
    EntityReferenceDto? EntityReference = null);