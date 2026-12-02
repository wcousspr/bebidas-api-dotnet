using crudEbancoDist8.Interfaces;
using crudEbancoDist8.Services;
using crudEbancoDist8.Mappings;
using crudEbancoDist8.Idempotency;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace crudEbancoDist8.Extensions;

public static class DependencyInjectionExtensions
{
    public static IServiceCollection AddApplicationServices(
        this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<CatalogIdempotencyContextFactory>();
        services.AddScoped<CatalogIdempotencyExecutor>();
        services.AddSingleton<CatalogCleanupThrottle>();
        services.AddScoped<CatalogIdempotencyCleanup>();
        services.AddScoped<CatalogCreationHttp>();
        services.AddScoped<IBebidasService, BebidasService>();

        services.AddScoped<ITokenService, TokenService>();

        services.AddScoped<IUserService, UserService>();

        services.AddAutoMapper(
       cfg => { },
       typeof(BebidasProfile)
   );

        return services;
    }
}
