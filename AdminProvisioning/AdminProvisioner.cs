using crudEbancoDist.Data;
using crudEbancoDist8.Idempotency;
using Npgsql;
using crudEbancoDist8.Authorization;
using crudEbancoDist8.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AdminProvisioning;

internal enum Outcome
{
    Provisioned, AlreadyAdmin, DryRunAllowed, InvalidTarget, UserMissing, RoleMissing,
    IneligibleAccount, AdminExists, Declined, LockUnavailable, IdentityRejected, VerificationFailed,
    DatabaseOrOperationFailed, Cancelled
}

internal sealed class AdminProvisioner(
    AppDbContext db, UserManager<Usuario> users, RoleManager<IdentityRole> roles, SignInManager<Usuario> signIn)
{
    internal async Task<Outcome> RunAsync(ProvisioningOptions target,
        Func<string, CancellationToken, Task<bool>> confirm, CancellationToken token)
    {
        await db.Database.OpenConnectionAsync(token);
        if (!await MatchesConnectedTargetAsync(target, token))
            return Outcome.InvalidTarget;

        var (_, blocked) = await CheckAsync(target.UserId, token);
        if (blocked is { } decision)
            return decision;
        if (target.DryRun)
            return Outcome.DryRunAllowed;
        if (!await confirm(target.Challenge, token))
            return Outcome.Declined;

        // Discard preflight tracking. All writes use freshly verified state inside one SQL transaction.
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        if (!await PostgresTransactionLock.AcquireAsync(db, "CodigoDosBares.FirstAdmin.v1", 10_000, token))
            return Outcome.LockUnavailable;
        if (!await MatchesConnectedTargetAsync(target, token))
            return Outcome.InvalidTarget;

        var (user, finalDecision) = await CheckAsync(target.UserId, token);
        if (finalDecision is { } finalBlock)
            return finalBlock;

        token.ThrowIfCancellationRequested();
        var result = await users.AddToRoleAsync(user!, AppRoles.Admin);
        token.ThrowIfCancellationRequested();
        if (!result.Succeeded)
            return Outcome.IdentityRejected;

        db.ChangeTracker.Clear();
        var updated = await users.FindByIdAsync(target.UserId);
        if (updated is null || !await users.IsInRoleAsync(updated, AppRoles.Admin))
            return Outcome.VerificationFailed;

        // Cancellation before this point rolls back; once committing, wait for the result.
        token.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
        return Outcome.Provisioned;
    }

    private async Task<(Usuario? User, Outcome? Blocked)> CheckAsync(string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var user = await users.FindByIdAsync(id);
        if (user is null || !string.Equals(user.Id, id, StringComparison.Ordinal))
            return (null, Outcome.UserMissing);
        if (!await roles.RoleExistsAsync(AppRoles.Admin))
            return (null, Outcome.RoleMissing);
        if (await users.IsInRoleAsync(user, AppRoles.Admin))
            return (null, Outcome.AlreadyAdmin);
        if ((await users.GetUsersInRoleAsync(AppRoles.Admin)).Count != 0)
            return (null, Outcome.AdminExists);
        if (!await signIn.CanSignInAsync(user) || !await users.HasPasswordAsync(user) ||
            (users.SupportsUserLockout && await users.IsLockedOutAsync(user)))
            return (null, Outcome.IneligibleAccount);
        token.ThrowIfCancellationRequested();
        return (user, null);
    }

    private async Task<bool> MatchesConnectedTargetAsync(ProvisioningOptions target, CancellationToken token)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandTimeout = 5;
        command.CommandText = "SELECT current_database(), session_user";
        var connection = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString());
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) && target.MatchesHost(connection.Host) && connection.Username is not null &&
            target.MatchesDatabase(reader.GetString(0), reader.GetString(1), connection.Username);
    }
}