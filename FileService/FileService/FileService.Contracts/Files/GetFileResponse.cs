namespace FileService.Contracts.Files;

/// <summary>
/// Ответ для получения готового файла. Владелец получает новую GET-ссылку после проверки статуса.
/// </summary>
/// <param name="FileId">ID доступного пользователю файла.</param>
/// <param name="Status">Для успешной выдачи ссылки должен быть READY.</param>
/// <param name="Metadata">Подтверждённые данные файла.</param>
/// <param name="Content">Новая временная GET-инструкция. URL не хранится в asset-е и создаётся на каждый успешный GET.</param>
public sealed record GetFileResponse(
    Guid FileId,
    FileStatus Status,
    FileMetadataDto Metadata,
    PresignedRequestDto Content);