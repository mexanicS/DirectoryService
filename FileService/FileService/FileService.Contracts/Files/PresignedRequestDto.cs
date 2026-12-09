namespace FileService.Contracts.Files;

/// <summary>
/// Инструкция для прямого HTTP-запроса браузера к object storage.
/// Presigned URL — временная подписанная ссылка: она разрешает конкретную операцию без выдачи клиенту ключей доступа.
/// Один DTO подходит для PUT при загрузке и GET при получении готового файла.
/// </summary>
/// <param name="Url">Готовый URL от provider-а. Его путь и параметры подписи нужно использовать без изменений.</param>
/// <param name="Method">HTTP-метод. В текущей инициации это PUT; для будущего получения файла будет GET.</param>
/// <param name="ExpiresAtUtc">Срок действия ссылки в UTC. Истёкшую PUT-ссылку не продлевают: клиент начинает новый flow.</param>
/// <param name="RequiredHeaders">Все обязательные HTTP-заголовки с точными значениями, например Content-Type.</param>
/// <remarks>
/// Подпись может зависеть от заголовков, поэтому браузер копирует весь RequiredHeaders,
/// а не придумывает свой набор. Токен авторизации приложения добавлять к storage-запросу не нужно.
/// Для PUT тело запроса — исходный File/Blob, без FormData или JSON с байтами.
/// Сама ссылка является временным доступом: её не следует публиковать или сохранять в БД.
/// </remarks>
public sealed record PresignedRequestDto(
    Uri Url,
    string Method,
    DateTime ExpiresAtUtc,
    IReadOnlyDictionary<string, string> RequiredHeaders);