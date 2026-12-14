using FileService.Core.Files;
using FileService.Core.Files.CompleteUpload;
using FileService.Core.Files.GetFile;
using FileService.Core.Files.InitiateUpload;
using FileService.Domain.MediaAssets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FileService.Core;

/// <summary>
/// Регистрация application-компонентов в контейнере Dependency Injection (DI).
/// DI создаёт объекты и передаёт им зависимости из конструкторов, когда они нужны HTTP-запросу.
/// </summary>
public static class Inject
{
    /// <summary>
    /// Подключает обработчики, фабрику, общую политику и часы.
    /// Возвращает services, чтобы можно было продолжать цепочку регистраций в Program.
    /// </summary>
    /// <param name="services">Контейнер DI, в который регистрируются application-компоненты.</param>
    public static IServiceCollection AddFileApplication(this IServiceCollection services)
    {
        // Singleton — один экземпляр на приложение: политика и системные часы общие для всех запросов.
        // TryAdd не заменяет уже зарегистрированный вариант. Это позволяет хосту или тесту дать свою политику и часы.
        services.TryAddSingleton(FilePolicy.Default);
        services.TryAddSingleton(TimeProvider.System);

        // Scoped — экземпляр на DI-scope, обычно на один HTTP-запрос.
        // Сценарии используют scoped-репозиторий и DbContext, поэтому обработчики тоже создаются в этом scope.
        services.AddScoped<UploadRequestFactory>();
        services.AddScoped<InitiateUploadHandler>();
        services.AddScoped<CompleteUploadHandler>();
        services.AddScoped<GetFileHandler>();
        services.AddScoped<GetOwnedMediaAssetHandler>();

        return services;
    }
}