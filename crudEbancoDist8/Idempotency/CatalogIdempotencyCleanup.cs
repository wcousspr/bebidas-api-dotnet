using Microsoft.EntityFrameworkCore;

namespace crudEbancoDist8.Idempotency;

public sealed class CatalogCleanupThrottle
{
    private readonly object _gate = new();
    private DateTimeOffset _next;

    internal bool TryEnter(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (now < _next)
                return false;
            _next = now.AddMinutes(15);
            return true;
        }
    }
}

// The HTTP flow calls this after sending a confirmed creation response.
public sealed class CatalogIdempotencyCleanup(
    CatalogIdempotencyContextFactory contexts, CatalogCleanupThrottle throttle, TimeProvider clock)
{
    public async Task<int> RunIfDueAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        if (!throttle.TryEnter(now))
            return 0;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        await using var db = contexts.Create();
        await using var transaction = await db.Database.BeginTransactionAsync(budget.Token);
        if (!await PostgresTransactionLock.AcquireAsync(db, "cdb:catalog-idempotency-cleanup", 0, budget.Token))
            return 0;

        var expired = await db.CatalogIdempotency.AsNoTracking().Where(row => row.StatusCode != null && row.ExpiresAtUtc <= now)
            .OrderBy(row => row.ExpiresAtUtc).ThenBy(row => row.UserId).ThenBy(row => row.Operation)
            .ThenBy(row => row.Key).Take(32)
            .Select(row => new CatalogKey(row.UserId, row.Operation, row.Key)).ToListAsync(budget.Token);
        var compacted = 0;
        foreach (var key in expired)
        {
            if (await PostgresTransactionLock.AcquireAsync(db, key.LockName(), 0, budget.Token))
                compacted += await key.Query(db).Where(row => row.StatusCode != null && row.ExpiresAtUtc <= now)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.StatusCode, (short?)null)
                        .SetProperty(row => row.ResponseBody, (string?)null)
                        .SetProperty(row => row.LocationPath, (string?)null), budget.Token);
        }
        await transaction.CommitAsync(budget.Token);
        return compacted;
    }
}
