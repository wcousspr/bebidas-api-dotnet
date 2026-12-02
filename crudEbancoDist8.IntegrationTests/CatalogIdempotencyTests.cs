using System.Text.Json;
using crudEbancoDist.Data;
using crudEbancoDist8.DTOs;
using crudEbancoDist8.Idempotency;
using crudEbancoDist8.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;

namespace crudEbancoDist8.IntegrationTests;

public sealed class CatalogIdempotencyTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private const string User = "fixture-user";
    private static readonly CatalogFingerprint Hash = CatalogFingerprint.Category(new() { Name = "Fixture category" });

    [RowVersionPersistenceTests.SqlFact]
    public async Task MeasureTombstoneHeapAndIndexesWithRepresentativeResourceReferences()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        await db.Database.ExecuteSqlRawAsync("""
            WITH Numbers AS (
                SELECT TOP (10000) CONVERT(int, ROW_NUMBER() OVER (ORDER BY (SELECT NULL))) AS n
                FROM sys.all_objects CROSS JOIN sys.all_objects AS others
            )
            INSERT dbo.CatalogIdempotency
                (UserId, Operation, [Key], RequestHash, HashVersion, ConfirmedAtUtc, ExpiresAtUtc, ResourceIdsJson)
            SELECT CONVERT(nvarchar(36), NEWID()), CASE WHEN n % 10 = 0 THEN 3 ELSE 1 + n % 2 END,
                NEWID(), CONVERT(binary(32), n), 1, '2026-12-01T12:00:00+00:00', '2026-12-03T12:00:00+00:00',
                CASE WHEN n % 10 = 0
                    THEN '[100000,100001,100002,100003,100004,100005,100006,100007,100008,100009]'
                    ELSE CONCAT('[', 100000 + n, ']') END
            FROM Numbers;
            """);
        Assert.Equal(10000, await db.CatalogIdempotency.CountAsync());
        var pages = await db.Database.SqlQueryRaw<long>("""
            SELECT SUM(reserved_page_count) AS [Value]
            FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID(N'dbo.CatalogIdempotency')
            GROUP BY index_id ORDER BY index_id
            """).ToListAsync();
        Assert.Equal(3, pages.Count);
        output.WriteLine($"Tombstone reserved pages (heap, PK, expiry index): {string.Join(", ", pages)}.");
    }

    [Fact]
    public void FingerprintsAreStableAndPreserveOperationSemantics()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var first = JsonSerializer.Deserialize<CreateBebidaDto>(
            """{"name":"Fixture","price":2.00,"quantity":5,"categoryId":1}""", options)!;
        var second = JsonSerializer.Deserialize<CreateBebidaDto>(
            """{"CategoryId":1,"Description":null,"Quantity":5,"Price":2,"Name":"Fixture"}""", options)!;
        Assert.Equal(CatalogFingerprint.Drink(first).Hash.ToArray(), CatalogFingerprint.Drink(second).Hash.ToArray());
        second.Name = " Fixture ";
        Assert.False(CatalogFingerprint.Drink(first).Hash.Span.SequenceEqual(CatalogFingerprint.Drink(second).Hash.Span));
        Assert.Equal(CatalogFingerprint.Batch([first]).Hash.ToArray(), CatalogFingerprint.Batch([second]).Hash.ToArray());
        second.Description = "";
        Assert.False(CatalogFingerprint.Batch([first, second]).Hash.Span
            .SequenceEqual(CatalogFingerprint.Batch([second, first]).Hash.Span));
        Assert.False(Hash.Hash.Span.SequenceEqual(
            CatalogFingerprint.Category(new() { Name = "Fixture category " }).Hash.Span));
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task MigrationIsAdditiveAndReplayIsIsolatedByExactUserAndOperation()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync("CdbIdempotencyMigration_",
            "20261130012932_AddOptimisticConcurrencyRowVersions");
        db.Categorias.Add(new Categoria { Name = "Legacy" });
        await db.SaveChangesAsync();
        await db.Database.MigrateAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal("Legacy", await db.Categorias.AsNoTracking().Select(c => c.Name).SingleAsync());

        var setup = Setup(db);
        var key = Guid.NewGuid();
        var created = await setup.Executor.ExecuteAsync(User, key, Hash, Create);
        var replay = await setup.Executor.ExecuteAsync(User, key, Hash, MustNotCreate);
        Assert.Equal(CatalogExecutionOutcome.Created, created.Outcome);
        Assert.Equal(CatalogExecutionOutcome.Replayed, replay.Outcome);
        Assert.Equal(created.Snapshot, replay.Snapshot);
        Assert.Equal(CatalogExecutionOutcome.Incompatible, (await setup.Executor.ExecuteAsync(User, key,
            CatalogFingerprint.Category(new() { Name = "Different" }), MustNotCreate)).Outcome);
        Assert.Equal(CatalogExecutionOutcome.Created, (await setup.Executor.ExecuteAsync(
            User.ToUpperInvariant(), key, Hash, Create)).Outcome);
        var otherOperation = CatalogFingerprint.Drink(new() { Name = "Fixture drink", Price = 2, CategoryId = 1 });
        Assert.Equal(CatalogExecutionOutcome.Created,
            (await setup.Executor.ExecuteAsync(User, key, otherOperation, CreateDrink)).Outcome);
        Assert.Equal(3, await db.CatalogIdempotency.CountAsync());
        Assert.Equal(3, await db.Categorias.CountAsync());
        Assert.Equal(1, await db.Bebidas.CountAsync());
        await Assert.ThrowsAsync<ArgumentException>(() => setup.Executor.ExecuteAsync(User + " ", key, Hash, MustNotCreate));
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task ConcurrentSameKeyWaitsThenReplaysWhileDifferentKeyCanCommit()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var pause = new Pause();
        var lockObserver = new ObserveLock();
        var setup = Setup(db, lockObserver);
        var key = Guid.NewGuid();
        var first = setup.Executor.ExecuteAsync(User, key, Hash, pause.Hold);
        await pause.Started.Task.WaitAsync(Deadline);
        try
        {
            var second = setup.Executor.ExecuteAsync(User, key, Hash, MustNotCreate);
            await lockObserver.SecondLock.Task.WaitAsync(Deadline);
            Assert.Equal(CatalogExecutionOutcome.Created,
                (await setup.Executor.ExecuteAsync(User, Guid.NewGuid(), Hash, Create)).Outcome);
            pause.Release.TrySetResult();
            Assert.Equal(CatalogExecutionOutcome.Replayed, (await second.WaitAsync(Deadline)).Outcome);
        }
        finally { pause.Release.TrySetResult(); }
        Assert.Equal(CatalogExecutionOutcome.Created, (await first.WaitAsync(Deadline)).Outcome);
        Assert.Equal(2, await db.Categorias.CountAsync());
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task LockTimeoutDoesNotRunCompetingCallback()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var pause = new Pause();
        var setup = Setup(db);
        var key = Guid.NewGuid();
        var first = setup.Executor.ExecuteAsync(User, key, Hash, pause.Hold);
        await pause.Started.Task.WaitAsync(Deadline);
        try
        {
            Assert.Equal(CatalogExecutionOutcome.InProgress,
                (await setup.Executor.RecoverAsync(User, key, Hash, CancellationToken.None)).Outcome);
            var wrongOperation = CatalogFingerprint.Drink(new() { Name = "Fixture drink", Price = 2, CategoryId = 1 });
            Assert.Equal(CatalogExecutionOutcome.OutcomeUnknown,
                (await setup.Executor.RecoverAsync(User, key, wrongOperation, CancellationToken.None)).Outcome);
            Assert.Equal(CatalogExecutionOutcome.InProgress,
                (await setup.Executor.ExecuteAsync(User, key, Hash, MustNotCreate).WaitAsync(Deadline)).Outcome);
        }
        finally { pause.Release.TrySetResult(); }
        Assert.Equal(CatalogExecutionOutcome.Created, (await first.WaitAsync(Deadline)).Outcome);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task FailureAndCancellationBeforeCommitRollBackCatalogAndLedger()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var setup = Setup(db);
        var key = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.Executor.ExecuteAsync(User, key, Hash,
            async (context, token) =>
            {
                await Create(context, token);
                throw new InvalidOperationException("fixture failure before commit");
            }));
        Assert.Equal(CatalogExecutionOutcome.RolledBack, (await setup.Executor.ExecuteAsync(User, key, Hash,
            async (context, token) => { await Create(context, token); return null; })).Outcome);

        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.Executor.ExecuteAsync(User, key, Hash,
            async (context, token) =>
            {
                var saved = await Create(context, token);
                cancellation.Cancel();
                return saved;
            }, cancellation.Token));
        Assert.Equal(0, await db.Categorias.CountAsync());
        Assert.Equal(0, await db.CatalogIdempotency.CountAsync());
        Assert.Equal(CatalogExecutionOutcome.Created, (await setup.Executor.ExecuteAsync(User, key, Hash, Create)).Outcome);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task SpecificKeyCollisionRollsBackLosingCatalogWriteAndRecoversWinner()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var setup = Setup(db);
        var key = Guid.NewGuid();
        var winner = new CatalogCreationSnapshot(200, """{"id":900}""");
        var replay = await setup.Executor.ExecuteAsync(User, key, Hash, async (context, token) =>
        {
            // A writer bypassing the cooperative lock still cannot bypass the composite PK.
            db.CatalogIdempotency.Add(Record(key, setup.Clock.GetUtcNow().AddHours(48), winner.ResponseBody));
            await db.SaveChangesAsync(token);
            return await Create(context, token);
        });
        Assert.Equal(CatalogExecutionOutcome.Replayed, replay.Outcome);
        Assert.Equal(winner, replay.Snapshot);
        Assert.Equal(0, await db.Categorias.CountAsync());
        Assert.Equal(1, await db.CatalogIdempotency.CountAsync());
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task OtherUniqueViolationIsNotMistakenForLedgerCollision()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        db.Add(new IdentityRole { Name = "Fixture", NormalizedName = "FIXTURE" });
        await db.SaveChangesAsync();
        var setup = Setup(db);
        await Assert.ThrowsAsync<DbUpdateException>(() => setup.Executor.ExecuteAsync(User, Guid.NewGuid(), Hash,
            async (context, token) =>
            {
                var result = await Create(context, token);
                context.Add(new IdentityRole { Name = "Fixture", NormalizedName = "FIXTURE" });
                return result;
            }));
        Assert.Equal(0, await db.Categorias.CountAsync());
        Assert.Equal(0, await db.CatalogIdempotency.CountAsync());
    }

    [RowVersionPersistenceTests.SqlFact]
    public Task CommittedButAckLostReconcilesWithoutAnotherCreation() => VerifyUnknown(committed: true);

    [RowVersionPersistenceTests.SqlFact]
    public Task MissingResultAfterCommitFailureRemainsUnknown() => VerifyUnknown(committed: false);

    private static async Task VerifyUnknown(bool committed)
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var setup = Setup(db, new LoseCommitAcknowledgment(committed));
        var key = Guid.NewGuid();
        var attempts = 0;
        var result = await setup.Executor.ExecuteAsync(User, key, Hash, (context, token) =>
        {
            Interlocked.Increment(ref attempts);
            return Create(context, token);
        });
        Assert.Equal(1, attempts);
        Assert.Equal(committed ? CatalogExecutionOutcome.Replayed : CatalogExecutionOutcome.OutcomeUnknown, result.Outcome);
        Assert.Equal(committed ? 1 : 0, await db.Categorias.CountAsync());
        Assert.Equal(committed ? 1 : 0, await db.CatalogIdempotency.CountAsync());
        var clean = Setup(db);
        var next = await clean.Executor.ExecuteAsync(User, key, Hash, committed ? MustNotCreate : Create);
        Assert.Equal(committed ? CatalogExecutionOutcome.Replayed : CatalogExecutionOutcome.Created, next.Outcome);
        Assert.Equal(1, await db.Categorias.CountAsync());
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task ExpiryAndCleanupAreBoundedAndPreserveCurrentRecords()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var setup = Setup(db);
        var validKey = Guid.NewGuid();
        var oldest = Guid.NewGuid();
        var now = setup.Clock.GetUtcNow();
        db.CatalogIdempotency.Add(Record(oldest, now.AddHours(-2)));
        db.CatalogIdempotency.AddRange(Enumerable.Range(0, 34).Select(_ => Record(Guid.NewGuid(), now.AddHours(-1))));
        db.CatalogIdempotency.Add(Record(validKey, now.AddHours(1)));
        await db.SaveChangesAsync();
        Assert.Equal(CatalogExecutionOutcome.Expired,
            (await setup.Executor.ExecuteAsync(User, oldest, Hash, MustNotCreate)).Outcome);
        Assert.Equal(32, await setup.Cleanup.RunIfDueAsync());
        Assert.Equal(0, await setup.Cleanup.RunIfDueAsync());
        Assert.Equal(36, await db.CatalogIdempotency.CountAsync());
        Assert.Equal(4, await db.CatalogIdempotency.CountAsync(row => row.ResponseBody != null));
        setup.Clock.Now = now.AddMinutes(15);
        Assert.Equal(3, await setup.Cleanup.RunIfDueAsync());
        Assert.Equal(validKey, await db.CatalogIdempotency.Where(row => row.ResponseBody != null).Select(row => row.Key).SingleAsync());
        Assert.Equal(35, await db.CatalogIdempotency.CountAsync(row => row.StatusCode == null && row.LocationPath == null));
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task ComplementaryMigrationBackfillsOrderedReferencesAndOriginalConfirmation()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync("CdbIdempotencyBackfill_",
            "20261201185837_AddCatalogIdempotency");
        var single = """{"id":91}""";
        var batch = """[{"id":42},{"id":7}]""";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT dbo.CatalogIdempotency (UserId, Operation, [Key], RequestHash, HashVersion, StatusCode, ResponseBody, ExpiresAtUtc)
            VALUES (N'fixture', 1, NEWID(), CONVERT(binary(32), 1), 1, 201, {single}, '2026-12-03T12:00:00+00:00'),
                   (N'fixture', 3, NEWID(), CONVERT(binary(32), 1), 1, 201, {batch}, '2026-12-03T12:00:00+00:00');
            """);
        await db.Database.MigrateAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        var records = await db.CatalogIdempotency.OrderBy(row => row.Operation).AsNoTracking().ToListAsync();
        Assert.Equal(new[] { "[91]", "[42,7]" }, records.Select(row => row.ResourceIdsJson));
        Assert.All(records, row => Assert.Equal(row.ExpiresAtUtc.AddHours(-48), row.ConfirmedAtUtc));
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task LargeBatchRemainsConfirmedAfterCompactionWithoutPartialReferences()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var setup = Setup(db);
        var key = Guid.NewGuid();
        var fingerprint = CatalogFingerprint.Batch([new() { Name = "Fixture", CategoryId = 1, Price = 1 }]);
        var snapshot = JsonSerializer.Serialize(Enumerable.Range(1_000_000_000, 200).Select(id => new { id }));
        var result = await setup.Executor.ExecuteAsync(User, key, fingerprint,
            (_, _) => Task.FromResult<CatalogCreationSnapshot?>(new(201, snapshot)));
        Assert.Equal(CatalogExecutionOutcome.Created, result.Outcome);
        var active = await setup.Executor.RecoverAsync(User, key, fingerprint, CancellationToken.None);
        Assert.Equal(snapshot, active.Snapshot!.ResponseBody);
        setup.Clock.Now = setup.Clock.Now.AddHours(49);
        Assert.Equal(1, await setup.Cleanup.RunIfDueAsync());
        var expired = await setup.Executor.RecoverAsync(User, key, fingerprint, CancellationToken.None);
        Assert.Equal(CatalogExecutionOutcome.Expired, expired.Outcome);
        Assert.NotNull(expired.Confirmation);
        Assert.Null(expired.Confirmation.ResourceIds);
        Assert.Null(expired.Snapshot);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task FailedCompactionCommitLeavesEverySnapshotIntact()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var setup = Setup(db, new LoseCommitAcknowledgment(committed: false));
        var key = Guid.NewGuid();
        db.CatalogIdempotency.Add(Record(key, setup.Clock.GetUtcNow().AddHours(-1), """{"id":19}"""));
        db.CatalogIdempotency.Add(Record(Guid.NewGuid(), setup.Clock.GetUtcNow().AddHours(-1)));
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<TimeoutException>(() => setup.Cleanup.RunIfDueAsync());
        Assert.Equal(2, await db.CatalogIdempotency.CountAsync(row => row.StatusCode != null && row.ResponseBody != null));
        Assert.Equal(CatalogExecutionOutcome.Expired,
            (await setup.Executor.RecoverAsync(User, key, Hash, CancellationToken.None)).Outcome);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task CompactionSkipsAnExpiredKeyHeldByAnotherTransaction()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var setup = Setup(db);
        var key = Guid.NewGuid();
        db.CatalogIdempotency.Add(Record(key, setup.Clock.GetUtcNow().AddHours(-1)));
        await db.SaveChangesAsync();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            var resource = "cdb:catalog-idempotency:" + Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"2:{key:N}:{User}")));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = {resource}, @LockMode = N'Exclusive',
                    @LockOwner = N'Transaction', @LockTimeout = 0, @DbPrincipal = N'public';
                IF @result < 0 THROW 51000, 'Fixture failed to acquire lock', 1;
                """);
            Assert.Equal(0, await setup.Cleanup.RunIfDueAsync());
            Assert.Equal(CatalogExecutionOutcome.InProgress,
                (await setup.Executor.RecoverAsync(User, key, Hash, CancellationToken.None)).Outcome);
        }
        Assert.Equal(1, await Setup(db).Cleanup.RunIfDueAsync());
        Assert.Equal(CatalogExecutionOutcome.Expired,
            (await setup.Executor.RecoverAsync(User, key, Hash, CancellationToken.None)).Outcome);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task DenyInsertBlocksBothCatalogTablesForRestrictedApplicationIdentity()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE USER CatalogMaintenanceFixture WITHOUT LOGIN;
            GRANT SELECT, INSERT ON dbo.Categorias TO CatalogMaintenanceFixture;
            GRANT SELECT, INSERT ON dbo.Bebidas TO CatalogMaintenanceFixture;
            DENY INSERT ON dbo.Categorias TO CatalogMaintenanceFixture;
            DENY INSERT ON dbo.Bebidas TO CatalogMaintenanceFixture;
            EXECUTE AS USER = 'CatalogMaintenanceFixture';
            BEGIN TRY
                IF HAS_PERMS_BY_NAME('dbo.Categorias', 'OBJECT', 'SELECT') <> 1
                    THROW 51000, 'Expected catalog reads to remain available', 1;
                BEGIN TRY
                    INSERT dbo.Categorias(Name) VALUES (N'Blocked fixture');
                    THROW 51001, 'Category insert was allowed', 1;
                END TRY BEGIN CATCH
                    IF ERROR_NUMBER() <> 229 THROW;
                END CATCH;
                BEGIN TRY
                    INSERT dbo.Bebidas(Name, Price, Quantity, CategoryId)
                    VALUES (N'Blocked fixture', 1, 1, 1);
                    THROW 51002, 'Drink insert was allowed', 1;
                END TRY BEGIN CATCH
                    IF ERROR_NUMBER() <> 229 THROW;
                END CATCH;
                REVERT;
            END TRY BEGIN CATCH
                REVERT;
                THROW;
            END CATCH;
            """);
    }

    [RowVersionPersistenceTests.SqlFact]
    public async Task OversizedSnapshotRollsBackPreviouslySavedResource()
    {
        await using var db = await RowVersionPersistenceTests.OpenFixtureAsync();
        var setup = Setup(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.Executor.ExecuteAsync(User, Guid.NewGuid(), Hash,
            async (context, token) =>
            {
                await Create(context, token);
                return new(200, JsonSerializer.Serialize(new string('x', 65_537)));
            }));
        Assert.Equal(0, await db.Categorias.CountAsync());
        Assert.Equal(0, await db.CatalogIdempotency.CountAsync());
    }

    private static async Task<CatalogCreationSnapshot?> Create(AppDbContext db, CancellationToken token)
    {
        var category = new Categoria { Name = "Fixture category" };
        db.Add(category);
        await db.SaveChangesAsync(token);
        return new(200, JsonSerializer.Serialize(new { id = category.Id }));
    }

    private static async Task<CatalogCreationSnapshot?> CreateDrink(AppDbContext db, CancellationToken token)
    {
        var drink = new Bebidas { Name = "Fixture drink", Price = 2, CategoryId = 1 };
        db.Add(drink);
        await db.SaveChangesAsync(token);
        return new(201, JsonSerializer.Serialize(new { id = drink.Id }), $"/api/bebidas/{drink.Id}");
    }

    private static Task<CatalogCreationSnapshot?> MustNotCreate(AppDbContext _, CancellationToken __) =>
        throw new InvalidOperationException("Unexpected second creation.");

    private static CatalogIdempotency Record(Guid key, DateTimeOffset expiry, string body = "{}") => new()
    {
        UserId = User, Operation = CatalogOperation.CreateCategory, Key = key,
        RequestHash = Hash.Hash.ToArray(), HashVersion = Hash.Version, ResponseBody = body,
        StatusCode = 200, ConfirmedAtUtc = expiry.AddHours(-48), ExpiresAtUtc = expiry
    };

    private static (CatalogIdempotencyExecutor Executor, CatalogIdempotencyCleanup Cleanup, ManualClock Clock)
        Setup(AppDbContext db, params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(db.Database.GetConnectionString(), sql => sql.EnableRetryOnFailure())
            .AddInterceptors(interceptors).Options;
        var factory = new CatalogIdempotencyContextFactory(db, options);
        var clock = new ManualClock();
        return (new(factory, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<CatalogIdempotencyExecutor>.Instance),
            new(factory, new CatalogCleanupThrottle(), clock), clock);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Pause
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<CatalogCreationSnapshot?> Hold(AppDbContext db, CancellationToken token)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(Deadline, token);
            return await Create(db, token);
        }
    }

    private sealed class ObserveLock : DbTransactionInterceptor
    {
        private int _locks;
        public TaskCompletionSource SecondLock { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            // The second operation has entered its transaction; the first still owns its lock.
            if (Interlocked.Increment(ref _locks) == 2)
                SecondLock.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class LoseCommitAcknowledgment(bool committed) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            committed ? ValueTask.FromResult(result) : throw new TimeoutException("fixture before commit");

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) => throw new TimeoutException("fixture after real commit");
    }
}
