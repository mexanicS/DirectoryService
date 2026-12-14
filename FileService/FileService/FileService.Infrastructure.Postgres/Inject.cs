using FileService.Core.Files;
using FileService.Core.Persistence;
using FileService.Infrastructure.Postgres.DataBase;
using FileService.Infrastructure.Postgres.Options;
using FileService.Infrastructure.Postgres.Persistence;
using FileService.Infrastructure.Postgres.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FileService.Infrastructure.Postgres;

/// <summary>
/// Подключает инфраструктуру Postgres к интерфейсам Core.
/// Обработчики знают IMediaAssetsRepository и IFileUnitOfWork, но не создают EF-реализации сами.
/// </summary>
public static class Inject
{
    /// <summary>
    /// Проверяет настройки подключения, регистрирует DbContext и реализации доступа к metadata.
    /// ValidateOnStart позволяет обнаружить неверную строку подключения при запуске, а не в первом запросе.
    /// </summary>
    /// <param name="services">Контейнер DI, в который добавляются зависимости.</param>
    /// <param name="configuration">Конфигурация приложения, из которой берутся параметры Postgres.</param>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PostgresOptions>()
            .Bind(configuration.GetSection(PostgresOptions.SECTION_NAME))
            .Validate(
                options => PostgresOptions.IsValidConnectionString(options.Database),
                "ConnectionStrings:Database must contain a valid PostgreSQL connection string with Host and Database.")
            .ValidateOnStart();

        // AddDbContext по умолчанию регистрирует scoped-контекст.
        // Поэтому репозиторий и Unit of Work внутри одного HTTP-запроса получат один и тот же экземпляр EF.
        services.AddDbContext<FileServiceDbContext>((provider, options) =>
            options.UseFileServicePostgres(provider.GetRequiredService<IOptions<PostgresOptions>>().Value.Database));

        // Привязываем интерфейсы Core к инфраструктурным классам.
        // Scoped не позволяет разным HTTP-запросам случайно разделить отслеживаемые изменения и пользователя.
        services.AddScoped<IMediaAssetsRepository, MediaAssetsRepository>();
        services.AddScoped<IFileUnitOfWork, FileUnitOfWork>();

        return services;
    }
}