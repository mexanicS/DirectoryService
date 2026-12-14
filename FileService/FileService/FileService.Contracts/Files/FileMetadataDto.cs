namespace FileService.Contracts.Files;

/// <summary>
/// Данные файла после подтверждения загрузки: отображаемое имя и metadata, прочитанная из хранилища.
/// Этот DTO используется контрактами будущих completion и GET; сама инициация ещё не знает фактические данные.
/// </summary>
/// <param name="FileName">Проверенное отображаемое имя из asset-а, а не технический storage key.</param>
/// <param name="SizeBytes">Фактический размер объекта, который должен быть получен из provider-а.</param>
/// <param name="ContentType">Сохранённый Content-Type объекта. Он не является результатом распознавания байтов.</param>
/// <param name="ETag">Необязательная непрозрачная метка хранилища. Её нельзя автоматически считать MD5 или SHA-256.</param>
/// <param name="ChecksumSha256">Подтверждённый SHA-256, если provider смог его получить. Текущий provider его не возвращает.</param>
/// <remarks>
/// Знак ? у ETag и ChecksumSha256 означает, что подтверждённое значение может отсутствовать.
/// Отсутствующую checksum нельзя заполнять данными клиента или выдавать за неё ETag.
/// </remarks>
public sealed record FileMetadataDto(
    string FileName,
    long SizeBytes,
    string ContentType,
    string? ETag,
    string? ChecksumSha256);