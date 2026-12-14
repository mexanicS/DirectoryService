using CSharpFunctionalExtensions;
using FileService.Contracts.Files;
using FileService.Domain.MediaAssets;
using SharedKernel;

namespace FileService.Core.Files.InitiateUpload;

/// <summary>
/// Преобразует непроверенный HTTP DTO в доменный MediaAsset.
/// Фабрика отвечает за переход от строк и чисел к типам, которые уже проверили свой формат.
/// Созданный объект пока находится только в памяти; обращений к БД и storage здесь нет.
/// </summary>
/// <remarks>
/// FilePolicy передаётся через конструктор, чтобы использовать одну согласованную политику.
/// Проверки назначения, лимитов и правила «черновик либо сущность» выполняет CreateForUpload.
/// Отдельный промежуточный UploadDefinition не нужен: результатом сразу служит агрегат.
/// </remarks>
public sealed class UploadRequestFactory(FilePolicy policy)
{
    /// <summary>
    /// Создаёт новый asset в AWAITING_UPLOAD или возвращает первую обнаруженную ошибку.
    /// Все Value ниже читаются только после IsFailure: это защищает от доступа к неуспешному Result.
    /// </summary>
    /// <param name="request">Заявленная клиентом metadata. null тоже обрабатывается через Error.</param>
    /// <param name="uploader">Уже проверенный автор, полученный обработчиком из ICurrentUser.</param>
    /// <param name="now">Время UTC из TimeProvider. Передаётся явно для согласованности и удобных тестов.</param>
    public Result<MediaAsset, Error> Create(
        InitiateUploadRequest? request,
        UploaderId uploader,
        DateTime now)
    {
        // Защита нужна и вне MVC: фабрику могут напрямую вызывать другие обработчики или тесты.
        if (request is null)
        {
            return FileErrors.Required(nameof(request));
        }

        // Проверяем именно enum контракта до преобразования в доменный enum.
        // Домен знает VIDEO, но простой upload API его не принимает. Также отсекаем 0 и неизвестные числа.
        if (!Enum.IsDefined(request.Kind))
        {
            return FileErrors.InvalidKind();
        }

        // Так же исключаем неизвестные назначения и LESSON_VIDEO, которого нет в этом контракте.
        if (!Enum.IsDefined(request.UsageType))
        {
            return FileErrors.InvalidUsage();
        }

        // Value Object (VO) — небольшой проверенный тип вместо произвольной строки или числа.
        // FileName проверяет отображаемое имя, MimeType — форму MIME, FileSize — положительный размер.
        // Лимиты по назначению сюда не копируем: они остаются в доменной FilePolicy.
        var fileName = FileName.Create(request.FileName);
        if (fileName.IsFailure)
        {
            return fileName.Error;
        }

        var contentType = MimeType.Create(request.ContentType);
        if (contentType.IsFailure)
        {
            return contentType.Error;
        }

        var size = FileSize.Create(request.SizeBytes);
        if (size.IsFailure)
        {
            return size.Error;
        }

        // Знак ? разрешает отсутствие привязки этого вида.
        // Конструкция is { } берёт значение только если оно не null. Непустой UUID проверяет DraftId.Create.
        DraftId? draftId = null;
        if (request.DraftId is { } draftGuid)
        {
            var draft = DraftId.Create(draftGuid);
            if (draft.IsFailure)
            {
                return draft.Error;
            }

            draftId = draft.Value;
        }

        // Если выбрана внешняя сущность, преобразуем обе части её ссылки в один доменный объект.
        // Проверяется формат типа и ID; запрос в БД другого сервиса здесь не выполняется.
        EntityReference? entityReference = null;
        if (request.EntityReference is { } reference)
        {
            var entity = EntityReference.Create(reference.Type, reference.Id);
            if (entity.IsFailure)
            {
                return entity.Error;
            }

            entityReference = entity.Value;
        }

        // Числовые коды Contracts и Domain закреплены в FS-1; допустимость значений уже проверена выше.
        // Домен проверит совместимость категории, назначения, MIME, размера и ровно одну привязку.
        // Так политика выполняется один раз, а бизнес-правила остаются рядом с агрегатом.
        return MediaAsset.CreateForUpload(
            (MediaKind)request.Kind, (UsageType)request.UsageType, fileName.Value,
            contentType.Value, size.Value, uploader, draftId, entityReference, policy, now);
    }
}