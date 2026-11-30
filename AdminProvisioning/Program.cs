using System.Text.Json;
using crudEbancoDist.Data;
using crudEbancoDist8.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AdminProvisioning;

internal static class CliProgram
{
    public static async Task<int> Main(string[] args)
    {
        var target = ProvisioningOptions.Parse(args);
        var operatorId = System.Environment.GetEnvironmentVariable("CDB_ADMIN_OPERATOR");
        var executionId = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;

        Outcome outcome;
        try
        {
            outcome = target is null ? Outcome.InvalidTarget : await ExecuteAsync(target, cancellation.Token);
        }
        catch (ArgumentException)
        {
            outcome = Outcome.InvalidTarget;
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            outcome = Outcome.Cancelled;
        }
        catch (Exception)
        {
            // Exceptions from providers may contain credentials or account details.
            outcome = Outcome.DatabaseOrOperationFailed;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            utc = DateTimeOffset.UtcNow,
            environment = target?.Environment,
            operatorDeclared = ProvisioningOptions.IsIdentifier(operatorId) ? operatorId : null,
            targetUserId = target?.UserId,
            operation = target?.DryRun == true ? "dry-run" : "provision-first-admin",
            result = outcome.ToString(),
            executionId
        }));

        if (outcome == Outcome.InvalidTarget)
            Console.Error.WriteLine("Confira ambiente, servidor e banco. Opções: --environment, --server, --database, --user, --dry-run, --allow-production.");
        if (outcome == Outcome.AdminExists)
            Console.Error.WriteLine("Já existe um administrador. Use o fluxo administrativo existente.");
        if (outcome == Outcome.DatabaseOrOperationFailed)
            Console.Error.WriteLine("Falha operacional. Em caso de dúvida sobre o commit, verifique o estado com dry-run.");

        return outcome switch
        {
            Outcome.Provisioned or Outcome.AlreadyAdmin or Outcome.DryRunAllowed => 0,
            Outcome.InvalidTarget => 2,
            Outcome.UserMissing or Outcome.RoleMissing or Outcome.IneligibleAccount or Outcome.AdminExists => 3,
            Outcome.Declined => 4,
            Outcome.IdentityRejected or Outcome.VerificationFailed or Outcome.LockUnavailable or Outcome.DatabaseOrOperationFailed => 5,
            Outcome.Cancelled => 130,
            _ => 5
        };
    }

    static async Task<Outcome> ExecuteAsync(ProvisioningOptions target, CancellationToken token)
    {
        var connection = target.ValidateConnection(
            System.Environment.GetEnvironmentVariable(ProvisioningOptions.EnvironmentVariable),
            System.Environment.GetEnvironmentVariable(ProvisioningOptions.ConnectionVariable));
        if (connection is null)
            return Outcome.InvalidTarget;

        var services = new ServiceCollection();
        services.AddLogging(); // No providers: the CLI emits its own bounded audit result.
        services.AddAuthenticationCore(); // Required by SignInManager; the CLI has no HTTP pipeline.
        services.AddDbContext<AppDbContext>(options => options.EnableSensitiveDataLogging(false)
            .UseSqlServer(connection, sql => sql.CommandTimeout(8)));
        services.AddProjectIdentity();
        services.AddScoped<AdminProvisioner>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AdminProvisioner>()
            .RunAsync(target, ConfirmAsync, token);
    }

    static async Task<bool> ConfirmAsync(string challenge, CancellationToken token)
    {
        if (Console.IsInputRedirected)
            return false;
        token.ThrowIfCancellationRequested();
        Console.Error.WriteLine($"Para prosseguir, digite exatamente: {challenge}");
        var answer = await Task.Run(Console.ReadLine, CancellationToken.None).WaitAsync(token);
        return string.Equals(answer, challenge, StringComparison.Ordinal);
    }
}
