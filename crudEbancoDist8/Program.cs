using crudEbancoDist.Data;
using crudEbancoDist8.Authorization;
using crudEbancoDist8.Extensions;
using crudEbancoDist8.Interface;
using crudEbancoDist8.Middlewares;
using crudEbancoDist8.Models;
using crudEbancoDist8.Options;
using crudEbancoDist8.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using System.Text;
using System.Diagnostics;


var builder = WebApplication.CreateBuilder(args);
var maintenance = MaintenanceMode.FromConfiguration(builder.Configuration,
    Environment.GetEnvironmentVariable("Maintenance__Enabled"));
builder.Services.AddSingleton(maintenance);

// Keep the native request Activity active when hosting diagnostics are filtered.
using var requestActivityListener = new ActivityListener
{
    ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
    SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.PropagationData
};
ActivitySource.AddActivityListener(requestActivityListener);

if (builder.Environment.IsProduction())
{
    builder.Logging.AddJsonConsole(options =>
    {
        options.IncludeScopes = false;
        options.UseUtcTimestamp = true;
        options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
    });
}

builder.Services.AddCors(options =>
{
    options.AddPolicy(MaintenanceMiddleware.CorsPolicy, policy =>
    {
        policy.WithOrigins(
                  "http://localhost:5173",
                  "https://codigo-dos-bares.onrender.com")
              .AllowAnyHeader()
              .AllowAnyMethod()
              .WithExposedHeaders("ETag");
    });
});

builder.Services.AddControllers(options => options.Filters.Add<ProblemTraceFilter>());
builder.Services.AddOptions<crudEbancoDist8.Idempotency.IdempotencyOptions>()
    .BindConfiguration("Idempotency").ValidateOnStart();
builder.Services.AddOptions<crudEbancoDist8.Concurrency.ConcurrencyOptions>()
    .BindConfiguration("Concurrency")
    .ValidateOnStart();
builder.Services.AddOptions<CompartilhamentoOptions>()
    .BindConfiguration(CompartilhamentoOptions.SectionName)
    .Validate(
        options => CompartilhamentoOptions.IsHttpOrigin(options.ApiBaseUrl) &&
                   CompartilhamentoOptions.IsHttpOrigin(options.FrontendBaseUrl),
        "As URLs base de compartilhamento devem ser origens HTTP ou HTTPS válidas.")
    .ValidateOnStart();
builder.Services.AddLoginRateLimiting();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition(
        "Bearer",
        new OpenApiSecurityScheme
        {
            Name = "Authorization",
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description =
                "Informe o JWT recebido no login."
        });

    options.AddSecurityRequirement(
        new OpenApiSecurityRequirement
        {
            {
                new OpenApiSecurityScheme
                {
                    Reference = new OpenApiReference
                    {
                        Type = ReferenceType.SecurityScheme,
                        Id = "Bearer"
                    }
                },
                Array.Empty<string>()
            }
        });
});

var jwtKey = builder.Configuration["Jwt:Key"]
    ?? throw new InvalidOperationException(
        "A chave JWT não foi configurada.");

var jwtIssuer = builder.Configuration["Jwt:Issuer"]
    ?? throw new InvalidOperationException(
        "O emissor JWT não foi configurado.");

var jwtAudience = builder.Configuration["Jwt:Audience"]
    ?? throw new InvalidOperationException(
        "A audiência JWT não foi configurada.");

builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme =
            JwtBearerDefaults.AuthenticationScheme;

        options.DefaultChallengeScheme =
            JwtBearerDefaults.AuthenticationScheme;

        options.DefaultScheme =
            JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters =
            new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,

                ValidIssuer = jwtIssuer,
                ValidAudience = jwtAudience,

                IssuerSigningKey =
                    new SymmetricSecurityKey(
                        Encoding.UTF8.GetBytes(jwtKey)),

                ClockSkew = TimeSpan.Zero
            };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(
        AppPolicies.GerenciarBebidas,
        policy =>
        {
            policy.RequireAuthenticatedUser();
            policy.RequireRole(AppRoles.Admin);
        });

    options.AddPolicy(
        AppPolicies.GerenciarUsuarios,
        policy =>
        {
            policy.RequireAuthenticatedUser();
            policy.RequireRole(AppRoles.Admin);
        });
});



var postgresConnection = builder.Configuration.GetConnectionString("DefaultConnection");
if (builder.Environment.IsProduction())
{
    try
    {
        var endpoint = new Npgsql.NpgsqlConnectionStringBuilder(postgresConnection);
        if (endpoint.Host is null || !System.Text.RegularExpressions.Regex.IsMatch(endpoint.Host,
                @"\A[a-zA-Z0-9-]+\.pooler\.supabase\.com\z") ||
            endpoint.Port != 5432 || endpoint.SslMode != Npgsql.SslMode.VerifyFull)
            throw new InvalidOperationException("Production requires the Supabase Session Pooler with SSL Mode=VerifyFull.");
    }
    catch (ArgumentException)
    {
        throw new InvalidOperationException("Invalid production PostgreSQL connection configuration.");
    }
}

builder.Services.AddDbContext<AppDbContext>(options =>
    options.EnableSensitiveDataLogging(false).UseNpgsql(
        postgresConnection,
        sqlOptions =>
        {
            sqlOptions.EnableRetryOnFailure(
                maxRetryCount: 5,
                maxRetryDelay: TimeSpan.FromSeconds(10),
                errorCodesToAdd: null
            );
        }
    ));



builder.Services.AddProjectIdentity();

builder.Services.AddApplicationServices();
builder.Services.AddScoped<IImageStorageService, CloudinaryImageStorageService>();
builder.Services.AddOperationalHealth(builder.Environment.IsEnvironment("Testing"), maintenance.Enabled);



var app = builder.Build();
app.Logger.LogInformation("Modo de manutenção habilitado: {MaintenanceEnabled}.", maintenance.Enabled);


app.UseMiddleware<ExceptionMiddleware>();

if (app.Environment.IsDevelopment() && !maintenance.Enabled)
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.EnablePersistAuthorization();
    });
}



if (!maintenance.Enabled)
{
    app.UseWhen(context => !context.Request.Path.StartsWithSegments("/health"),
        branch => branch.UseHttpsRedirection());
}

app.UseRouting();
if (maintenance.Enabled)
{
    app.UseMiddleware<MaintenanceMiddleware>();
    app.UseWhen(context => !context.Request.Path.StartsWithSegments("/health"),
        branch => branch.UseHttpsRedirection());

    foreach (var path in new[] { "/health/live", "/health/ready", "/api/bebidas", "/api/categorias" })
    {
        app.MapMethods(path, [HttpMethods.Options], () => Results.StatusCode(StatusCodes.Status503ServiceUnavailable))
            .WithOrder(-1)
            .WithMetadata(new MaintenanceReadAttribute());
    }
}
app.UseCors(MaintenanceMiddleware.CorsPolicy);
app.UseAuthentication();

app.UseAuthorization();
app.UseRateLimiter();
app.UseRoleInitializationGate();
app.MapOperationalHealth();

app.MapControllers();

app.Run();

public partial class Program
{
}
