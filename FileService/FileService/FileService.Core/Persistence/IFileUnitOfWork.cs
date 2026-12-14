using CSharpFunctionalExtensions;
using SharedKernel;

namespace FileService.Core.Persistence;

/// <summary>
/// Единая точка сохранения изменений текущего запроса.
/// Unit of Work означает «единица работы»: связанные изменения должны попасть в БД вместе.
/// Интерфейс позволяет Core не знать, что сохранение реализовано через EF Core.
/// </summary>
public interface IFileUnitOfWork
{
    /// <summary>
    /// Атомарно сохраняет отслеживаемый агрегат и его storage reference.
    /// UnitResult сообщает об успехе или ошибке, но не содержит отдельного Value.
    /// При возвращённой ошибке реализация очищает отслеживание: повтор должен заново загрузить данные.
    /// </summary>
    /// <param name="cancellationToken">Отмена вызывающим кодом распространяется как отмена, а не как доменная ошибка.</param>
    Task<UnitResult<Error>> SaveChangesAsync(CancellationToken cancellationToken);
}