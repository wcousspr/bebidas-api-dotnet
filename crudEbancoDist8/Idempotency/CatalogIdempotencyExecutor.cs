using System.Text.Json;
using crudEbancoDist.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace crudEbancoDist8.Idempotency;

public sealed class CatalogIdempotencyExecutor(
    CatalogIdempotencyContextFactory contexts, TimeProvider clock, ILogger<CatalogIdempotencyExecutor> logger)
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(48);
    private static readonly TimeSpan CommitBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RecoveryBudget = TimeSpan.FromSeconds(5);

    // The callback must use the supplied context for all database writes and must not start
    // its own transaction, commit the current one, or invoke external services.
    public async Task<CatalogExecutionResult> ExecuteAsync(string userId, Guid key, CatalogFingerprint fingerprint,
        Func<AppDbContext, CancellationToken, Task<CatalogCreationSnapshot?>> create, CancellationToken token = default)
    {
        var scope = new CatalogKey(userId, fingerprint.Operation, key);
        scope.Validate();
        var collision = false;
        try
        {
            return await ExecuteTransactionAsync(scope, fingerprint, create, token);
        }
        catch (KeyCollision)
        {
            collision = true;
        }
        catch (CommitUnconfirmed)
        {
            logger.LogWarning("Commit de criação do catálogo sem confirmação. Operação: {Operation}.", scope.Operation);
        }

        // Disposal of the original transaction and context precedes this independent read.
        // Absence does not prove rollback, even if the verification query succeeds.
        using var budget = new CancellationTokenSource(RecoveryBudget);
        try
        {
            await using var db = contexts.Create();
            var stored = await scope.Query(db).AsNoTracking().SingleOrDefaultAsync(budget.Token);
            if (stored is not null)
            {
                if (collision)
                    return Classify(stored, fingerprint);
                if (Matches(stored, fingerprint))
                {
                    logger.LogInformation("Commit de criação confirmado por reconciliação. Operação: {Operation}.",
                        scope.Operation);
                    return Classify(stored, fingerprint);
                }
            }
        }
        catch (Exception error)
        {
            logger.LogWarning("Verificação de idempotência indisponível. Operação: {Operation}. Tipo: {ErrorType}.",
                scope.Operation, error.GetType().Name);
        }
        return new(CatalogExecutionOutcome.OutcomeUnknown);
    }

    public async Task<CatalogExecutionResult> RecoverAsync(string userId, Guid key, CatalogFingerprint fingerprint,
        CancellationToken token)
    {
        var scope = new CatalogKey(userId, fingerprint.Operation, key);
        scope.Validate();
        using var deadline = new CancellationTokenSource(RecoveryBudget);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try
        {
            await using var db = contexts.Create();
            await using var transaction = await db.Database.BeginTransactionAsync(budget.Token);
            if (!await CatalogIdempotencySql.LockAsync(db, scope.LockName(), 2_000, budget.Token))
                return new(CatalogExecutionOutcome.InProgress);

            var stored = await scope.Query(db).AsNoTracking().SingleOrDefaultAsync(budget.Token);
            return stored is null ? new(CatalogExecutionOutcome.OutcomeUnknown) : Classify(stored, fingerprint);
        }
        catch (Exception error) when (error is SqlException or TimeoutException or CatalogLockFailure ||
                                      error is OperationCanceledException && !token.IsCancellationRequested)
        {
            logger.LogWarning("Catalog recovery unavailable. Operation: {Operation}. Error type: {ErrorType}.",
                scope.Operation, error.GetType().Name);
            return new(CatalogExecutionOutcome.OutcomeUnknown);
        }
    }

    private async Task<CatalogExecutionResult> ExecuteTransactionAsync(CatalogKey scope, CatalogFingerprint fingerprint,
        Func<AppDbContext, CancellationToken, Task<CatalogCreationSnapshot?>> create, CancellationToken token)
    {
        await using var db = contexts.Create();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        if (!await CatalogIdempotencySql.LockAsync(db, scope.LockName(), 2_000, token))
            return new(CatalogExecutionOutcome.InProgress);

        var existing = await scope.Query(db).AsNoTracking().SingleOrDefaultAsync(token);
        if (existing is not null)
            return Classify(existing, fingerprint);

        var snapshot = await create(db, token);
        if (snapshot is null)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return new(CatalogExecutionOutcome.RolledBack);
        }
        var references = ValidateSnapshot(snapshot, scope.Operation);
        var confirmed = clock.GetUtcNow().ToUniversalTime();
        db.CatalogIdempotency.Add(new CatalogIdempotency
        {
            UserId = scope.UserId,
            Operation = scope.Operation,
            Key = scope.Key,
            RequestHash = fingerprint.Hash.ToArray(),
            HashVersion = fingerprint.Version,
            ResponseBody = snapshot.ResponseBody,
            StatusCode = snapshot.StatusCode,
            LocationPath = snapshot.LocationPath,
            ResourceIdsJson = references,
            ConfirmedAtUtc = confirmed,
            ExpiresAtUtc = confirmed.Add(Retention)
        });
        try
        {
            await db.SaveChangesAsync(token);
        }
        catch (DbUpdateException error) when (CatalogIdempotencySql.IsKeyCollision(error))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw new KeyCollision();
        }

        token.ThrowIfCancellationRequested();
        using var budget = new CancellationTokenSource(CommitBudget);
        try
        {
            await transaction.CommitAsync(budget.Token);
        }
        catch (Exception)
        {
            throw new CommitUnconfirmed();
        }
        return new(CatalogExecutionOutcome.Created, snapshot);
    }

    private CatalogExecutionResult Classify(CatalogIdempotency row, CatalogFingerprint fingerprint)
    {
        if (!Matches(row, fingerprint))
            return new(CatalogExecutionOutcome.Incompatible);

        var confirmation = new CatalogConfirmation(row.ConfirmedAtUtc, row.ExpiresAtUtc,
            row.ResourceIdsJson is null ? null : JsonSerializer.Deserialize<int[]>(row.ResourceIdsJson));
        return row.ExpiresAtUtc <= clock.GetUtcNow() || row.StatusCode is null
            ? new(CatalogExecutionOutcome.Expired, Confirmation: confirmation)
            : new(CatalogExecutionOutcome.Replayed, new(row.StatusCode.Value, row.ResponseBody!, row.LocationPath), confirmation);
    }

    private static bool Matches(CatalogIdempotency row, CatalogFingerprint fingerprint) =>
        row.HashVersion == fingerprint.Version && fingerprint.Hash.Span.SequenceEqual(row.RequestHash);

    private static string? ValidateSnapshot(CatalogCreationSnapshot snapshot, CatalogOperation operation)
    {
        if (snapshot.StatusCode is < 200 or > 299 ||
            string.IsNullOrEmpty(snapshot.ResponseBody) ||
            snapshot.ResponseBody.Length > CatalogIdempotencyMapping.SnapshotBytes / sizeof(char) ||
            (snapshot.LocationPath is { } location &&
                (location.Length > CatalogIdempotencyMapping.LocationLength ||
                 !location.StartsWith("/api/", StringComparison.Ordinal) || location.Contains('\\') ||
                 location.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))))
            throw new InvalidOperationException("Invalid catalog idempotency response snapshot.");

        using var json = JsonDocument.Parse(snapshot.ResponseBody);
        var body = json.RootElement;
        if (operation != CatalogOperation.CreateDrinkBatch)
        {
            if (!TryReadId(body, out var id))
                throw new InvalidOperationException("Missing catalog resource ID.");
            return JsonSerializer.Serialize(new[] { id });
        }

        var ids = new List<int>();
        foreach (var item in body.EnumerateArray())
        {
            if (!TryReadId(item, out var id))
                throw new InvalidOperationException("Missing catalog resource ID.");
            ids.Add(id);
        }
        var references = JsonSerializer.Serialize(ids);
        return references.Length <= CatalogIdempotencyMapping.ResourceIdsBytes ? references : null;
    }

    private static bool TryReadId(JsonElement body, out int id)
    {
        id = 0;
        return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("id", out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out id) && id > 0;
    }

    private sealed class KeyCollision : Exception;
    private sealed class CommitUnconfirmed : Exception;
}
