using System.Net;
using System.Net.Http.Json;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Text.Json;
using crudEbancoDist8.Idempotency;
using crudEbancoDist8.IntegrationTests.Services;
using crudEbancoDist8.Interface;
using crudEbancoDist8.Models;
using crudEbancoDist8.Options;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Npgsql;
using crudEbancoDist.Data;

namespace crudEbancoDist8.IntegrationTests;

public class MaintenanceModeTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private const string Origin = "https://codigo-dos-bares.onrender.com";

    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void ReadsStartupSetting(string? value, bool expected)
    {
        var values = new Dictionary<string, string?>();
        if (value is not null)
            values.Add("Maintenance:Enabled", value);
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        Assert.Equal(expected, MaintenanceMode.FromConfiguration(config).Enabled);
    }

    [Theory]
    [InlineData("true", "TRUE", true)]
    [InlineData("false", "false", false)]
    [InlineData("true", null, true)]
    public void AcceptsCompatibleEnvironment(string environment, string? effective, bool expected)
    {
        Assert.Equal(expected, MaintenanceMode.FromConfiguration(Configuration(effective), environment).Enabled);
    }

    [Theory]
    [InlineData("true", "false", "Conflito")]
    [InlineData("false", "true", "Conflito")]
    [InlineData("", "false", "variável")]
    [InlineData("invalid", "true", "variável")]
    [InlineData("true", "invalid", "true ou false")]
    public void RejectsInvalidOrConflictingValues(string environment, string effective, string diagnostic)
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => MaintenanceMode.FromConfiguration(Configuration(effective), environment));
        Assert.Contains(diagnostic, error.Message);
    }

    [Fact]
    public async Task RealHostRefusesCommandLineOverrideOfExplicitMaintenance()
    {
        var assembly = typeof(Program).Assembly.Location;
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.ArgumentList.Add(assembly);
        info.ArgumentList.Add("--Maintenance:Enabled=false");
        info.Environment["Maintenance__Enabled"] = "true";
        info.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        info.Environment["Jwt__Key"] = new string('x', 48);
        info.Environment["Jwt__Issuer"] = "fixture";
        info.Environment["Jwt__Audience"] = "fixture";
        info.Environment["ConnectionStrings__DefaultConnection"] = "Host=127.0.0.1;Port=1;Database=unused";
        using var process = Process.Start(info)!;
        try
        {
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(0, process.ExitCode);
            Assert.Contains("Conflito entre Maintenance__Enabled", await stderr);
            Assert.DoesNotContain("Now listening", await stdout);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    private static IConfiguration Configuration(string? value) =>
        new ConfigurationBuilder().AddInMemoryCollection(value is null
            ? []
            : new Dictionary<string, string?> { ["Maintenance:Enabled"] = value }).Build();

    [Theory]
    [InlineData("")]
    [InlineData("yes")]
    [InlineData("1")]
    public void InvalidSettingAbortsHostStartup(string value)
    {
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("Maintenance:Enabled", value));
        var error = Assert.Throws<InvalidOperationException>(() => host.CreateClient());
        Assert.Contains("Maintenance:Enabled", error.Message);
    }

    [Theory]
    [InlineData("GET", "/unknown")]
    [InlineData("GET", "/swagger")]
    [InlineData("HEAD", "/health/live")]
    [InlineData("TRACE", "/api/bebidas")]
    [InlineData("GET", "/api/bebidas/paginado")]
    [InlineData("GET", "/api/bebidas/1")]
    [InlineData("GET", "/api/bebidas/1/edicao")]
    [InlineData("GET", "/api/categorias/1")]
    [InlineData("GET", "/compartilhar/produto/1")]
    [InlineData("POST", "/health/ready")]
    [InlineData("POST", "/api/auth/login")]
    [InlineData("POST", "/api/auth/register")]
    [InlineData("POST", "/api/account/users/123/roles/admin")]
    [InlineData("POST", "/api/bebidas")]
    [InlineData("POST", "/api/bebidas/lote")]
    [InlineData("POST", "/api/bebidas/recuperacao")]
    [InlineData("POST", "/api/bebidas/lote/recuperacao")]
    [InlineData("POST", "/api/bebidas/1/imagem")]
    [InlineData("PUT", "/api/bebidas/1")]
    [InlineData("DELETE", "/api/bebidas/1")]
    [InlineData("POST", "/api/categorias")]
    [InlineData("POST", "/api/categorias/recuperacao")]
    [InlineData("POST", "/api/bebidasestudo/lote")]
    [InlineData("PUT", "/api/bebidasestudo/1")]
    [InlineData("PUT", "/api/categorias/1")]
    [InlineData("DELETE", "/api/categorias/1")]
    public async Task BlocksDirectRequestsBeforeRedirectAndAuthorization(string method, string path)
    {
        using var host = CreateHost();
        using var client = host.CreateClient(new()
        {
            BaseAddress = new Uri("http://localhost"),
            AllowAutoRedirect = false
        });
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await client.SendAsync(request);
        await AssertBlocked(response, method != "HEAD");
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    [InlineData("/api/bebidas")]
    [InlineData("/api/categorias")]
    public async Task AllowsGetPreflightFromConfiguredOrigin(string path)
    {
        using var host = CreateHost();
        using var client = CreateClient(host);
        using var request = Preflight(path, Origin, "GET");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(Origin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal("GET", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Methods")));
    }

    [Fact]
    public async Task EveryAllowedGetHasExactlyOnePreflightAndThereAreNoExtraPreflights()
    {
        using var host = CreateHost();
        using var client = CreateClient(host);
        using var live = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        var routes = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.Any(item => item.GetType().FullName ==
                "crudEbancoDist8.Middlewares.MaintenanceReadAttribute"))
            .ToArray();
        var get = routes.Where(HandlesGet).Select(Path).Order().ToArray();
        var options = routes.Where(endpoint => HasMethod(endpoint, HttpMethods.Options)).Select(Path).Order().ToArray();
        Assert.Equal(["/api/bebidas", "/api/categorias", "/health/live", "/health/ready"], get);
        Assert.Equal(get, options);
        Assert.Equal(get.Length + options.Length, routes.Length);

        static bool HandlesGet(RouteEndpoint endpoint) =>
            endpoint.Metadata.GetMetadata<HttpMethodMetadata>() is null || HasMethod(endpoint, HttpMethods.Get);
        static bool HasMethod(RouteEndpoint endpoint, string method) =>
            endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method) is true;
        static string Path(RouteEndpoint endpoint) => "/" + endpoint.RoutePattern.RawText!.TrimStart('/').ToLowerInvariant();
    }

    [Theory]
    [InlineData("/api/bebidas", Origin, "POST")]
    [InlineData("/api/bebidas", "https://untrusted.example", "GET")]
    [InlineData("/api/categorias", Origin, "HEAD")]
    [InlineData("/api/auth/login", Origin, "GET")]
    [InlineData("/api/bebidas", Origin, null)]
    public async Task RejectsOtherOptionsWithoutCorsPermission(string path, string origin, string? method)
    {
        using var host = CreateHost();
        using var client = CreateClient(host);
        using var request = Preflight(path, origin, method);
        using var response = await client.SendAsync(request);
        await AssertBlocked(response);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task ActualBlockedRequestExposesProblemDetailsToConfiguredOrigin()
    {
        using var host = CreateHost();
        using var client = CreateClient(host);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login");
        request.Headers.Add("Origin", Origin);
        using var response = await client.SendAsync(request);
        await AssertBlocked(response);
        Assert.Equal(Origin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
    }

    [Fact]
    public async Task LivenessRemainsAvailableWhenDatabaseIsDown()
    {
        using var host = CreateHost("Host=127.0.0.1;Port=1;Database=unused;Timeout=1", environment: "Development");
        using var client = CreateClient(host);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task AllowsPublicCatalogReads()
    {
        await using var database = await BebidasTestContext.CreateAsync();
        using var host = CreateHost(configure: services =>
        {
            services.RemoveAll<AppDbContext>();
            services.AddSingleton(database.Context);
        });
        using var client = CreateClient(host);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/bebidas")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/categorias")).StatusCode);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task StartupWithMissingRolesNeverCreatesThemEvenWithWritePermissions()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        await SeedAdminRole(db);
        using var host = CreateHost(db.Database.GetConnectionString(), "Development");
        using var client = CreateClient(host);
        await WaitForRoleCheck(host);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(["Admin"], await db.Roles.Select(role => role.Name).ToArrayAsync());
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task ReadinessTracksRoleRemovalRestorationAndTimesOutOnLockedTable()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        await SeedAdminRole(db);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO catalog."AspNetRoles" ("Id", "Name", "NormalizedName") VALUES ('fixture-user', 'User', 'USER')
            """);
        using var host = CreateHost(db.Database.GetConnectionString(), "Development");
        using var client = CreateClient(host);
        client.Timeout = TimeSpan.FromSeconds(9);
        await WaitForRoleCheck(host);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        await db.Database.ExecuteSqlRawAsync("""DELETE FROM catalog."AspNetRoles" WHERE "Id" = 'fixture-user'""");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.False(await db.Roles.AnyAsync(role => role.NormalizedName == "USER"));
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO catalog."AspNetRoles" ("Id", "Name", "NormalizedName") VALUES ('fixture-user', 'User', 'USER')
            """);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);

        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""LOCK TABLE catalog."AspNetRoles" IN ACCESS EXCLUSIVE MODE""");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        await transaction.RollbackAsync();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task RestrictedPostgresPreservesRowsReceiptsSequencesAndMakesNoImageCalls()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        await SeedAdminRole(db);
        db.Roles.Add(new IdentityRole { Name = "User", NormalizedName = "USER" });
        var user = new Usuario { Id = "fixture-maintenance-user", UserName = "fixture-admin", NormalizedUserName = "FIXTURE-ADMIN" };
        db.Users.Add(user);
        var category = new Categoria { Name = "Fixture" };
        db.Bebidas.Add(new Bebidas { Name = "Fixture drink", Category = category, Price = 8m, Quantity = 4 });
        var key = Guid.NewGuid();
        db.CatalogIdempotency.Add(new CatalogIdempotency
        {
            UserId = user.Id, Operation = CatalogOperation.CreateCategory, Key = key,
            RequestHash = new byte[32], HashVersion = 1, StatusCode = 200,
            ResponseBody = """{"id":1,"name":"Fixture"}""", ResourceIdsJson = "[1]",
            ConfirmedAtUtc = DateTimeOffset.UtcNow.AddDays(-3), ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(-1)
        });
        await db.SaveChangesAsync();
        var before = await Snapshot(db);

        var imageStorage = new Mock<IImageStorageService>(MockBehavior.Strict);
        using var callbacks = new CleanupEvents();
        var statements = new ConcurrentQueue<string>();
        var imageResolutions = 0;
        var restricted = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            Username = $"cdb_maintenance_{Guid.NewGuid():N}",
            Password = Guid.NewGuid().ToString("N"),
            Pooling = false
        };
        await db.Database.OpenConnectionAsync();
        await using var admin = db.Database.GetDbConnection().CreateCommand();
        admin.CommandText = $"""
            CREATE ROLE "{restricted.Username}" LOGIN PASSWORD '{restricted.Password}';
            GRANT USAGE ON SCHEMA catalog TO "{restricted.Username}";
            GRANT SELECT ON ALL TABLES IN SCHEMA catalog TO "{restricted.Username}";
            """;
        await admin.ExecuteNonQueryAsync();
        try
        {
            await using (var connection = new NpgsqlConnection(restricted.ConnectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT (SELECT count(*) = 10 AND bool_and(
                            has_table_privilege(current_user, oid, 'SELECT')
                            AND NOT has_table_privilege(current_user, oid, 'INSERT,UPDATE,DELETE,TRUNCATE,TRIGGER')
                            AND NOT has_any_column_privilege(current_user, oid, 'INSERT,UPDATE,REFERENCES')
                            AND NOT pg_has_role(current_user, relowner, 'USAGE'))
                        FROM pg_class WHERE relnamespace = 'catalog'::regnamespace AND relkind = 'r')
                    AND (SELECT count(*) = 4 AND bool_and(
                            NOT has_sequence_privilege(current_user, oid, 'USAGE,UPDATE')
                            AND NOT pg_has_role(current_user, relowner, 'USAGE'))
                        FROM pg_class WHERE relnamespace = 'catalog'::regnamespace AND relkind = 'S')
                    AND NOT has_schema_privilege(current_user, 'catalog', 'CREATE')
                    """, connection);
                Assert.Equal(true, await command.ExecuteScalarAsync());
            }

            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (Equals(activity.GetTagItem("db.namespace"), restricted.Database)
                        && activity.GetTagItem("db.query.text") is string sql)
                        statements.Enqueue(sql);
                }
            };
            ActivitySource.AddActivityListener(listener);

            await using (var deniedConnection = new NpgsqlConnection(restricted.ConnectionString))
            {
                await deniedConnection.OpenAsync();
                await using var denied = new NpgsqlCommand(
                    """SELECT nextval('catalog."Categorias_Id_seq"')""", deniedConnection);
                var error = await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync());
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
                Assert.Contains(statements, sql => sql.Contains("nextval", StringComparison.Ordinal));
                statements.Clear();
            }

            using (var host = CreateHost(restricted.ConnectionString, "Development", services =>
            {
                services.AddLogging(builder => builder.AddProvider(callbacks)
                    .AddFilter<CleanupEvents>(typeof(CatalogCreationHttp).FullName, LogLevel.Debug));
                services.RemoveAll<IImageStorageService>();
                services.AddScoped(_ =>
                {
                    Interlocked.Increment(ref imageResolutions);
                    return imageStorage.Object;
                });
            }))
            using (var client = CreateClient(host))
            {
                client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, "Admin");
                client.DefaultRequestHeaders.Add("Idempotency-Key", key.ToString());
                await WaitForRoleCheck(host);
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/bebidas")).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/categorias")).StatusCode);
                // Catalog reads may resolve the storage facade, whose Cloudinary client is lazy.
                var readsOnlyResolutions = imageResolutions;
                using var upload = new MultipartFormDataContent
                {
                    { new ByteArrayContent([255, 216, 255, 217]), "file", "fixture.jpg" }
                };
                await AssertBlocked(await client.PostAsync("/api/bebidas/1/imagem", upload));
                await AssertBlocked(await client.DeleteAsync("/api/bebidas/1"));
                await AssertBlocked(await client.PostAsJsonAsync("/api/auth/login", new { email = "fixture@example.invalid", password = "fixture" }));
                await AssertBlocked(await client.PostAsJsonAsync("/api/categorias", new { name = "Fixture" }));
                await AssertBlocked(await client.PostAsJsonAsync("/api/categorias/recuperacao", new { name = "Fixture" }));
                Assert.Equal(readsOnlyResolutions, imageResolutions);
            }
            imageStorage.VerifyNoOtherCalls();
            Assert.Contains(statements, sql => sql.Contains("SELECT EXISTS", StringComparison.Ordinal)
                && sql.Contains("catalog.\"AspNetRoles\"", StringComparison.Ordinal));
            Assert.Contains(statements, sql => sql.Contains("Categorias", StringComparison.Ordinal));
            Assert.Contains(statements, sql => sql.Contains("Bebidas", StringComparison.Ordinal));
            Assert.All(statements, sql =>
            {
                Assert.StartsWith("SELECT", sql.TrimStart(), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotMatch(@"(?i)\b(INSERT|UPDATE|DELETE|TRUNCATE|CREATE|ALTER|DROP|GRANT|REVOKE|COPY|CALL|DO|nextval|setval)\b", sql);
            });
            Assert.Equal(0, callbacks.Scheduled);
            Assert.Equal(0, callbacks.Started);
            Assert.Equal(before, await Snapshot(db));

            // Positive control on the same disposable database, after the maintenance assertions.
            using var normal = CreateHost(db.Database.GetConnectionString(), configure: services =>
                services.AddLogging(builder => builder.AddProvider(callbacks)
                    .AddFilter<CleanupEvents>(typeof(CatalogCreationHttp).FullName, LogLevel.Debug)),
                maintenanceEnabled: false);
            using var normalClient = CreateClient(normal);
            normalClient.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, "Admin");
            normalClient.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var created = await normalClient.PostAsJsonAsync("/api/categorias", new { name = "Controle positivo" });
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            await callbacks.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, callbacks.Scheduled);
            Assert.Equal(1, callbacks.Started);
            Assert.Contains(statements, sql => sql.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            admin.CommandText = $"""DROP OWNED BY "{restricted.Username}"; DROP ROLE "{restricted.Username}";""";
            await admin.ExecuteNonQueryAsync();
        }
    }

    private WebApplicationFactory<Program> CreateHost(string? connection = null, string environment = "Testing",
        Action<IServiceCollection>? configure = null, bool maintenanceEnabled = true) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("Maintenance:Enabled", maintenanceEnabled ? "true" : "false");
            if (connection is not null)
                builder.UseSetting("ConnectionStrings:DefaultConnection", connection);
            builder.ConfigureTestServices(services =>
            {
                services.Configure<HttpsRedirectionOptions>(options => options.HttpsPort = 443);
                configure?.Invoke(services);
            });
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> host) =>
        host.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

    private static HttpRequestMessage Preflight(string path, string origin, string? method)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.Add("Origin", origin);
        if (method is not null)
            request.Headers.Add("Access-Control-Request-Method", method);
        return request;
    }

    private static async Task AssertBlocked(HttpResponseMessage response, bool expectBody = true)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Null(response.Headers.RetryAfter);
            Assert.Null(response.Headers.Location);
            if (!expectBody)
                return;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(503, document.RootElement.GetProperty("status").GetInt32());
            Assert.Equal("urn:codigo-dos-bares:maintenance", document.RootElement.GetProperty("type").GetString());
            Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("traceId").GetString()));
        }
    }

    private static Task WaitForRoleCheck(WebApplicationFactory<Program> host) =>
        Assert.Single(host.Services.GetServices<IHostedService>().OfType<BackgroundService>())
            .ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));

    private static async Task SeedAdminRole(AppDbContext db)
    {
        db.Roles.Add(new IdentityRole { Name = "Admin", NormalizedName = "ADMIN" });
        await db.SaveChangesAsync();
    }

    private sealed class CleanupEvents : ILoggerProvider
    {
        private int _scheduled;
        private int _started;
        public int Scheduled => Volatile.Read(ref _scheduled);
        public int Started => Volatile.Read(ref _started);
        public TaskCompletionSource StartedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string categoryName) => new Capture(this, categoryName);
        public void Dispose() { }

        private sealed class Capture(CleanupEvents owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => category == typeof(CatalogCreationHttp).FullName;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel))
                    return;
                if (eventId.Name == "CatalogCleanupScheduled")
                    Interlocked.Increment(ref owner._scheduled);
                if (eventId.Name == "CatalogCleanupStarted")
                {
                    Interlocked.Increment(ref owner._started);
                    owner.StartedSignal.TrySetResult();
                }
            }
        }
    }

    private static async Task<string> Snapshot(AppDbContext db)
    {
        string[] tables = ["AspNetRoles", "AspNetUsers", "AspNetRoleClaims", "AspNetUserClaims",
            "AspNetUserLogins", "AspNetUserRoles", "AspNetUserTokens", "Categorias", "Bebidas", "CatalogIdempotency"];
        string[] sequences = ["AspNetRoleClaims", "AspNetUserClaims", "Categorias", "Bebidas"];
        var values = tables.Select(table => $"""
            (SELECT jsonb_agg(jsonb_build_array(to_jsonb(t), t.xmin::text) ORDER BY to_jsonb(t)) FROM catalog."{table}" t)
            """).Concat(sequences.Select(table => $"""
            (SELECT jsonb_build_array(last_value, is_called) FROM catalog."{table}_Id_seq")
            """));
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = $"SELECT jsonb_build_array({string.Join(", ", values)})::text";
            return (string)(await command.ExecuteScalarAsync())!;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
