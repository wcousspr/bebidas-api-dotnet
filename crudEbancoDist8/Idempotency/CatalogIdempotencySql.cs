using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using crudEbancoDist.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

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

internal static class CatalogIdempotencySql
{
    public static async Task<bool> LockAsync(AppDbContext db, string name, int timeoutMs, CancellationToken token)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandTimeout = 4;
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = N'Exclusive',
                @LockOwner = N'Transaction', @LockTimeout = @timeout, @DbPrincipal = N'public';
            SELECT @result;
            """;
        command.Parameters.Add(new SqlParameter("@resource", System.Data.SqlDbType.NVarChar, 255) { Value = name });
        command.Parameters.Add(new SqlParameter("@timeout", System.Data.SqlDbType.Int) { Value = timeoutMs });
        var result = await command.ExecuteScalarAsync(token);
        token.ThrowIfCancellationRequested();
        return result switch
        {
            0 or 1 => true,
            -1 => false,
            _ => throw new CatalogLockFailure(result as int?)
        };
    }

    public static bool IsKeyCollision(DbUpdateException error) =>
        error.InnerException is SqlException sql &&
        sql.Errors.Cast<SqlError>().Any(entry => entry.Number is 2601 or 2627 &&
            entry.Message.Contains($"'{CatalogIdempotencyMapping.KeyName}'", StringComparison.Ordinal));
}

internal sealed class CatalogLockFailure(int? result) : InvalidOperationException($"SQL application lock failed ({result}).");

public sealed class CatalogIdempotencyContextFactory(AppDbContext source, DbContextOptions<AppDbContext> options)
{
    public AppDbContext Create()
    {
        var connection = new SqlConnectionStringBuilder(source.Database.GetConnectionString())
        {
            ApplicationIntent = ApplicationIntent.ReadWrite,
            ConnectRetryCount = 0,
            ConnectTimeout = 5,
            Enlist = false
        };
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options)
            .UseSqlServer(connection.ConnectionString, sql =>
                sql.CommandTimeout(8).ExecutionStrategy(deps => new NonRetryingExecutionStrategy(deps)))
            .Options);
    }
}
