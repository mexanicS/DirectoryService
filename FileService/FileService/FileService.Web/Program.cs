using FileService.Core;
using FileService.Core.Authentication;
using FileService.Infrastructure.Postgres;
using FileService.Infrastructure.S3;
using FileService.Web;
using FileService.Web.Authentication;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;

// Точка сборки приложения: сначала регистрируем классы в DI, затем собираем HTTP-конвейер.
// Core описывает сценарии и интерфейсы, Web связывает их с ASP.NET и инфраструктурными реализациями.
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers().ConfigureApiBehaviorOptions(FileApiErrorResponses.ConfigureMvc);

// В Development проверяем подпись локальных JWT. Ключ берётся из User Secrets.
var authentication = builder.Services.AddAuthentication();
if (builder.Environment.IsDevelopment())
{
    authentication.AddJwtBearer();
}

// Подключаем фабрику запроса, обработчики, общую FilePolicy и TimeProvider из Core.
builder.Services.AddFileApplication();

// Разрешаем HttpCurrentUser получать HttpContext текущего запроса вне controller-а.
// Scoped-адаптер реализует интерфейс Core; сам Core от ASP.NET не зависит.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, HttpCurrentUser>();

// Репозиторий metadata и Unit of Work используют Postgres и один scoped DbContext.
// Существующий provider из FS-2 отдельно регистрирует IObjectStorage для presigned URL.
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddS3Storage(builder.Configuration);
builder.Services.AddHealthChecks().AddDbContextCheck<FileServiceDbContext>("postgres", tags: ["ready"]);
builder.Services.AddOpenApi();

var app = builder.Build();

if (app.Configuration.GetValue<bool>("Database:ApplyMigrations"))
{
    await using var scope = app.Services.CreateAsyncScope();

    var dbContext = scope.ServiceProvider
        .GetRequiredService<FileServiceDbContext>();

    app.Logger.LogInformation("Applying database migrations");

    await dbContext.Database.MigrateAsync();

    app.Logger.LogInformation("Database migrations applied");
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseWhen(context => context.Request.Path.StartsWithSegments("/api/files"), FileApiErrorResponses.Use);
app.UseHttpsRedirection();

// Порядок важен: аутентификация сначала заполняет HttpContext.User,
// затем авторизация может проверять права. Без настроенной схемы подтверждённые claims сами не появятся.
// В текущем файловом endpoint-е отсутствие пользователя обрабатывает ICurrentUser с ответом 401.
app.UseAuthentication();
app.UseAuthorization();

// Подключаем маршруты controller-ов, в том числе новый POST /api/files/uploads.
app.MapControllers();
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = registration => registration.Tags.Contains("ready"),
});

app.Run();