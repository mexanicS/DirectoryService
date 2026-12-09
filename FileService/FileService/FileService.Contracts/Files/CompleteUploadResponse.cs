namespace FileService.Contracts.Files;

/// <summary>
/// Контракт успешного ответа будущего endpoint-а подтверждения загрузки.
/// Такой ответ допустим только после проверки объекта через provider и сохранения готового состояния.
/// Наличие DTO само по себе ещё не реализует completion.
/// </summary>
/// <param name="FileId">ID подтверждённого файла, который был выдан при инициации.</param>
/// <param name="Status">После успешного простого completion ожидается READY.</param>
/// <param name="Metadata">Фактические данные хранилища, а не повтор заявленных клиентом размера и MIME.</param>
public sealed record CompleteUploadResponse(
    Guid FileId,
    FileStatus Status,
    FileMetadataDto Metadata);