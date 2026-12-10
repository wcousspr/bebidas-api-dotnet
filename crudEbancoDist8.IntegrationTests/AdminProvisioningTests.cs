using System.Diagnostics;
using System.Text.Json;
using AdminProvisioning;
using crudEbancoDist.Data;
using crudEbancoDist8.Authorization;
using crudEbancoDist8.Extensions;
using crudEbancoDist8.Models;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace crudEbancoDist8.IntegrationTests;

public sealed class AdminProvisioningTests
{
    private const string FixtureVariable = "CDB_TEST_POSTGRES";
    private static readonly string[] LocalArguments =
        ["--environment", "Development", "--server", "127.0.0.1", "--database", "fixture-db", "--user", "fixture-user"];

    [Fact]
    public void LocalConfigurationRejectsAnotherEnvironmentDatabaseAndRemoteServer()
    {
        var target = Assert.IsType<ProvisioningOptions>(ProvisioningOptions.Parse(LocalArguments));
        const string local = "Host=127.0.0.1;Port=5432;Database=fixture-db;Username=local";
        Assert.NotNull(target.ValidateConnection("Development", local));
        Assert.Null(target.ValidateConnection("Production", local));
        Assert.Null(target.ValidateConnection("Development", local.Replace("fixture-db", "other-db")));
        Assert.Null(target.ValidateConnection("Development", local.Replace("127.0.0.1", "example.database.windows.net")));
        Assert.Null(ProvisioningOptions.Parse([.. LocalArguments, "--connection", "not-allowed"]));
    }

    [Fact]
    public void ProductionRequiresOptInAndVerifiedSupabaseTlsConfiguration()
    {
        string[] args =
            ["--environment", "Production", "--server", "abcdefghijklmnopqrst", "--database", "fixture-db", "--user", "fixture-user"];
        Assert.Null(ProvisioningOptions.Parse(args));
        var target = Assert.IsType<ProvisioningOptions>(ProvisioningOptions.Parse([.. args, "--allow-production"]));
        const string pooler = "Host=aws-fixture.pooler.supabase.com;Port=5432;Database=fixture-db;Username=provisioner.abcdefghijklmnopqrst;SSL Mode=VerifyFull";
        Assert.NotNull(target.ValidateConnection("Production", pooler));
        Assert.Null(target.ValidateConnection("Production", pooler.Replace("VerifyFull", "Require")));
        Assert.Null(target.ValidateConnection("Production", pooler.Replace("abcdefghijklmnopqrst", "zyxwvutsrqponmlkjihg")));
    }

    [Fact]
    public async Task CliDatabaseFailureDoesNotLogConnectionCredentials()
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        // Use the test runtime configuration for the copied CLI assembly.
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.ChangeExtension(typeof(AdminProvisioningTests).Assembly.Location, ".runtimeconfig.json"));
        start.ArgumentList.Add("--depsfile");
        start.ArgumentList.Add(Path.ChangeExtension(typeof(AdminProvisioningTests).Assembly.Location, ".deps.json"));
        start.ArgumentList.Add(typeof(AdminProvisioner).Assembly.Location);
        foreach (var arg in LocalArguments.Append("--dry-run"))
            start.ArgumentList.Add(arg);
        start.Environment[ProvisioningOptions.EnvironmentVariable] = "Development";
        start.Environment[ProvisioningOptions.ConnectionVariable] =
            "Host=127.0.0.1;Port=1;Database=fixture-db;Username=privacy-fixture-user;Password=privacy-fixture-password";
        start.Environment["CDB_ADMIN_OPERATOR"] = "operator-fixture";

        using var process = Process.Start(start)!;
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await process.WaitForExitAsync(timeout.Token);
        var output = await outputTask;
        Assert.DoesNotContain("privacy-fixture", output + await errorTask);
        Assert.DoesNotContain("127.0.0.1", output);
        Assert.Equal(5, process.ExitCode);
        using var audit = JsonDocument.Parse(output);
        Assert.Equal("DatabaseOrOperationFailed", audit.RootElement.GetProperty("result").GetString());
        Assert.Equal("operator-fixture", audit.RootElement.GetProperty("operatorDeclared").GetString());
    }

    [SqlFixtureFact]
    public async Task SuccessfulProvisioningIsIdempotentAndBlocksAnotherTarget()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = await fixture.CreateUserAsync();
        var other = await fixture.CreateUserAsync();
        Assert.Equal(Outcome.Provisioned, await fixture.RunAsync(first));
        Assert.Equal(Outcome.AlreadyAdmin, await fixture.RunAsync(first, confirm: UnexpectedConfirmation));
        Assert.Equal(Outcome.AdminExists, await fixture.RunAsync(other, confirm: UnexpectedConfirmation));
        Assert.Equal(new[] { first }, await fixture.AdminsAsync());
    }

    [SqlFixtureFact]
    public async Task MissingUserRoleAndUnsafeAccountAreRejected()
    {
        await using var fixture = await Fixture.CreateAsync(createRole: false);
        var noPassword = await fixture.CreateUserAsync(withPassword: false);
        Assert.Equal(Outcome.UserMissing, await fixture.RunAsync("missing-user", confirm: UnexpectedConfirmation));
        Assert.Equal(Outcome.RoleMissing, await fixture.RunAsync(noPassword, confirm: UnexpectedConfirmation));
        await fixture.CreateAdminRoleAsync();
        Assert.Equal(Outcome.IneligibleAccount, await fixture.RunAsync(noPassword, confirm: UnexpectedConfirmation));
        var locked = await fixture.CreateUserAsync(locked: true);
        Assert.Equal(Outcome.IneligibleAccount, await fixture.RunAsync(locked, confirm: UnexpectedConfirmation));
        Assert.Empty(await fixture.AdminsAsync());
    }

    [SqlFixtureFact]
    public async Task DryRunWrongDestinationAndDeclinedConfirmationLeaveMembershipEmpty()
    {
        await using var fixture = await Fixture.CreateAsync();
        var id = await fixture.CreateUserAsync();
        Assert.Equal(Outcome.DryRunAllowed, await fixture.RunAsync(id, dryRun: true, confirm: UnexpectedConfirmation));
        Assert.Equal(Outcome.InvalidTarget, await fixture.RunAsync(id, server: "wrong-server", confirm: UnexpectedConfirmation));
        Assert.Equal(Outcome.InvalidTarget, await fixture.RunAsync(id, database: "wrong-db", confirm: UnexpectedConfirmation));
        Assert.Equal(Outcome.Declined, await fixture.RunAsync(id, confirm: (_, _) => Task.FromResult(false)));
        Assert.Empty(await fixture.AdminsAsync());
    }

    [SqlFixtureFact]
    public async Task ConcurrentConfirmedAttemptsCanProvisionOnlyOneAdministrator()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = await fixture.CreateUserAsync();
        var second = await fixture.CreateUserAsync();
        var bothConfirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        async Task<bool> Confirm(string _, CancellationToken token)
        {
            if (Interlocked.Increment(ref arrivals) == 2)
                bothConfirmed.TrySetResult();
            await bothConfirmed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            return true;
        }
        var results = await Task.WhenAll(fixture.RunAsync(first, confirm: Confirm),
            fixture.RunAsync(second, confirm: Confirm));
        Assert.Single(results, result => result == Outcome.Provisioned);
        Assert.Single(results, result => result == Outcome.AdminExists);
        Assert.Equal(results[0] == Outcome.Provisioned ? first : second, Assert.Single(await fixture.AdminsAsync()));
    }

    [SqlFixtureFact]
    public async Task IdentityValidationFailureDoesNotPersistRole()
    {
        await using var fixture = await Fixture.CreateAsync();
        var id = await fixture.CreateUserAsync();
        Assert.Equal(Outcome.IdentityRejected, await fixture.RunAsync(id, rejectIdentityUpdate: true));
        Assert.Empty(await fixture.AdminsAsync());
    }

    [SqlFixtureFact]
    public async Task CancellationAfterIdentitySavesRollsBackTheTransaction()
    {
        await using var fixture = await Fixture.CreateAsync();
        var id = await fixture.CreateUserAsync();
        using var cancelled = new CancellationTokenSource();
        var interceptor = new CancelAfterSaving(cancelled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.RunAsync(id, token: cancelled.Token, interceptor: interceptor));
        Assert.True(interceptor.Saved);
        Assert.Empty(await fixture.AdminsAsync());
    }

    private static Task<bool> UnexpectedConfirmation(string challenge, CancellationToken token) =>
        throw new InvalidOperationException("This outcome must be resolved before confirmation.");

    private sealed class SqlFixtureFactAttribute : FactAttribute
    {
        public SqlFixtureFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(FixtureVariable)))
                Skip = $"Requires isolated PostgreSQL configured through {FixtureVariable}.";
        }
    }

    private sealed class Fixture(string connection, string server, string database) : IAsyncDisposable
    {
        private readonly ServiceProvider _services = BuildServices(connection);

        internal static async Task<Fixture> CreateAsync(bool createRole = true)
        {
            await using var db = await RowVersionPersistenceTests.OpenFixtureAsync("cdb_admin_");
            var pg = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString());
            var fixture = new Fixture(pg.ConnectionString, pg.Host!, pg.Database!);
            try
            {

                if (createRole)
                    await fixture.CreateAdminRoleAsync();
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        internal async Task CreateAdminRoleAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            Assert.True((await scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>()
                .CreateAsync(new IdentityRole(AppRoles.Admin))).Succeeded);
        }

        internal async Task<string> CreateUserAsync(bool withPassword = true, bool locked = false)
        {
            await using var scope = _services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<Usuario>>();
            var name = Guid.NewGuid().ToString("N");
            var user = new Usuario { UserName = name, Email = $"{name}@example.test" };
            Assert.True((withPassword ? await users.CreateAsync(user, "Fixture123!") : await users.CreateAsync(user)).Succeeded);
            if (locked)
                Assert.True((await users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(1))).Succeeded);
            return user.Id;
        }

        internal async Task<Outcome> RunAsync(string id, bool dryRun = false,
            Func<string, CancellationToken, Task<bool>>? confirm = null, string? server = null, string? database = null,
            bool rejectIdentityUpdate = false, CancellationToken token = default, IInterceptor? interceptor = null)
        {
            await using var provider = BuildServices(connection, rejectIdentityUpdate, interceptor);
            await using var scope = provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AdminProvisioner>()
                .RunAsync(new ProvisioningOptions("Development", server ?? this.serverName, database ?? this.databaseName,
                    id, dryRun, false), confirm ?? ((_, _) => Task.FromResult(true)), token);
        }

        private string serverName => server;
        private string databaseName => database;

        internal async Task<string[]> AdminsAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<UserManager<Usuario>>()
                .GetUsersInRoleAsync(AppRoles.Admin)).Select(user => user.Id).ToArray();
        }

        private static ServiceProvider BuildServices(string connection, bool rejectUpdate = false, IInterceptor? interceptor = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAuthenticationCore();
            services.AddDbContext<AppDbContext>(options =>
            {
                options.UseNpgsql(connection);
                if (interceptor is not null)
                    options.AddInterceptors(interceptor);
            });
            var identity = services.AddProjectIdentity();
            if (rejectUpdate)
                identity.AddUserValidator<RejectUpdate>();
            services.AddScoped<AdminProvisioner>();
            return services.BuildServiceProvider();
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();
    }

    private sealed class RejectUpdate : IUserValidator<Usuario>
    {
        public Task<IdentityResult> ValidateAsync(UserManager<Usuario> manager, Usuario user) =>
            Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "FixtureRejection" }));
    }

    private sealed class CancelAfterSaving(CancellationTokenSource cancellation) : SaveChangesInterceptor
    {
        public bool Saved { get; private set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            Saved = true;
            cancellation.Cancel();
            return ValueTask.FromResult(result);
        }
    }
}
