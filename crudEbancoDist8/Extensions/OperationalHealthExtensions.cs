using crudEbancoDist.Data;
using crudEbancoDist8.Authorization;
using crudEbancoDist8.Data;
using crudEbancoDist8.Middlewares;
using crudEbancoDist8.Options;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace crudEbancoDist8.Extensions;

public static class OperationalHealthExtensions
{
    private const string ReadyTag = "ready";
    internal static readonly object ReadinessCauseKey = new();

    public static void AddOperationalHealth(this IServiceCollection services, bool testing, bool maintenance = false)
    {
        services.AddSingleton(new RoleInitializationState(testing));
        if (!testing)
        {
            services.AddScoped<InitializationRoleManager>();
            services.AddHostedService<RoleInitializationService>();
        }

        var checks = services.AddHealthChecks();
        if (!maintenance)
            checks.AddCheck<RoleInitializationCheck>("role-initialization", tags: [ReadyTag]);

        checks.AddCheck<SqlReadinessCheck>("sql-readiness", tags: [ReadyTag],
            timeout: TimeSpan.FromSeconds(3));
    }

    public static void MapOperationalHealth(this WebApplication app)
    {
        app.MapHealthChecks("/health/live", CreateOptions(_ => false))
            .WithMetadata(new MaintenanceReadAttribute()).AllowAnonymous();
        app.MapHealthChecks("/health/ready",
            CreateOptions(check => check.Tags.Contains(ReadyTag)))
            .WithMetadata(new MaintenanceReadAttribute()).AllowAnonymous();
    }

    public static void UseRoleInitializationGate(this WebApplication app)
    {
        var state = app.Services.GetRequiredService<RoleInitializationState>();
        app.Use(async (context, next) =>
        {
            if (!state.IsReady &&
                context.GetEndpoint()?.Metadata.GetMetadata<RequiresInitializedRolesAttribute>() is not null)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.Headers.CacheControl = "no-store";
                return;
            }

            await next(context);
        });
    }

    private static HealthCheckOptions CreateOptions(Func<HealthCheckRegistration, bool> predicate) =>
        new()
        {
            Predicate = predicate,
            AllowCachingResponses = false,
            ResultStatusCodes =
            {
                [HealthStatus.Healthy] = StatusCodes.Status200OK,
                [HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable,
                [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable
            },
            ResponseWriter = (context, report) =>
            {
                if (report.Status != HealthStatus.Healthy)
                {
                    context.Items[ReadinessCauseKey] = string.Join(",",
                        report.Entries.Where(entry => entry.Value.Status != HealthStatus.Healthy)
                            .Select(entry => entry.Key).Order(StringComparer.Ordinal));
                }
                context.Response.ContentType = "text/plain; charset=utf-8";
                return context.Response.WriteAsync(
                    report.Status == HealthStatus.Healthy ? "ok" : "unavailable", context.RequestAborted);
            }
        };
}

internal sealed class RoleInitializationCheck(RoleInitializationState state) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken) =>
        Task.FromResult(state.IsReady ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy());
}

internal sealed class SqlReadinessCheck(AppDbContext db, ILookupNormalizer normalizer,
    MaintenanceMode? maintenance = null) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken)
    {
        var settings = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            Timeout = 3,
            CommandTimeout = 3
        };
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 3;
        if (maintenance?.Enabled == true)
        {
            command.CommandText = """
                SELECT EXISTS (SELECT 1 FROM catalog."AspNetRoles" WHERE "NormalizedName" = @admin)
                   AND EXISTS (SELECT 1 FROM catalog."AspNetRoles" WHERE "NormalizedName" = @member)
                """;
            command.Parameters.AddWithValue("admin", normalizer.NormalizeName(AppRoles.Admin)!);
            command.Parameters.AddWithValue("member", normalizer.NormalizeName(AppRoles.User)!);
            if (await command.ExecuteScalarAsync(cancellationToken) is not true)
                return HealthCheckResult.Unhealthy("Roles obrigatórias ausentes.");
        }
        else
        {
            command.CommandText = "SELECT 1";
            await command.ExecuteScalarAsync(cancellationToken);
        }
        return HealthCheckResult.Healthy();
    }
}
