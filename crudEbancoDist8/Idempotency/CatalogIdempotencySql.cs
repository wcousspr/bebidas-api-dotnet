using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using crudEbancoDist.Data;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Buffers.Binary;
using System.Diagnostics;

namespace crudEbancoDist8.Idempotency;

internal readonly record struct CatalogKey(string UserId, CatalogOperation Operation, Guid Key)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public void Validate()
    {
        if (string.IsNullOrEmpty(UserId) || UserId.Length > CatalogIdempotencyMapping.UserIdLength ||
            UserId.EndsWith(' ') || UserId.Any(char.IsControl) || Key == Guid.Empty || !Enum.IsDefined(Operation))
            throw new ArgumentException("Invalid idempotency scope.");
        _ = Utf8.GetByteCount(UserId);
    }

    public string LockName()
    {
        var scope = string.Create(CultureInfo.InvariantCulture, $"{(short)Operation}:{Key:N}:{UserId}");
        return "cdb:catalog-idempotency:" + Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(scope)));
    }

    public IQueryable<CatalogIdempotency> Query(AppDbContext db)
    {
        var (user, operation, key) = this;
        return db.CatalogIdempotency.Where(row => row.UserId == user && row.Operation == operation && row.Key == key);
    }
}

public static class PostgresTransactionLock
{
    public static async Task<bool> AcquireAsync(AppDbContext db, string name, int timeoutMs, CancellationToken token)
    {
        var key = BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
        var elapsed = Stopwatch.StartNew();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandTimeout = 4;
        command.CommandText = "SELECT pg_try_advisory_xact_lock(@key)";
        command.Parameters.Add(new NpgsqlParameter<long>("key", key));

        while (true)
        {
            if (await command.ExecuteScalarAsync(token) is true)
                return true;
            var remaining = timeoutMs - elapsed.Elapsed.TotalMilliseconds;
            if (remaining <= 0)
                return false;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(50, remaining)), token);
        }
    }
}

internal static class CatalogIdempotencySql
{
    public static bool IsKeyCollision(DbUpdateException error) =>
        error.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: CatalogIdempotencyMapping.KeyName
        };
}
public sealed class CatalogIdempotencyContextFactory(AppDbContext source, DbContextOptions<AppDbContext> options)
{
    public AppDbContext Create()
    {
        var connection = new NpgsqlConnectionStringBuilder(source.Database.GetConnectionString())
        {


            Timeout = 5,
            Enlist = false
        };
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options)
            .UseNpgsql(connection.ConnectionString, sql =>
                sql.CommandTimeout(8).ExecutionStrategy(deps => new NonRetryingExecutionStrategy(deps)))
            .Options);
    }
}
