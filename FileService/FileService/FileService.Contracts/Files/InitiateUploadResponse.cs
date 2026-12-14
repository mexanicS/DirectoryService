namespace FileService.Contracts.Files;

/// <summary>
/// Ответ на успешную регистрацию файла и подготовку прямой загрузки.
/// Обработчик возвращает его только после сохранения asset-а и зарезервированного ключа в БД.
/// </summary>
/// <param name="FileId">ID созданного asset-а. Позже клиент передаст его в маршрут подтверждения.</param>
/// <param name="Status">После инициации равен UPLOADING. Это ещё не доказательство существования объекта в storage.</param>
/// <param name="Upload">Полная инструкция для PUT в хранилище: временный URL, метод, срок действия и headers.</param>
public sealed record InitiateUploadResponse(
    Guid FileId,
    FileStatus Status,
    PresignedRequestDto Upload);