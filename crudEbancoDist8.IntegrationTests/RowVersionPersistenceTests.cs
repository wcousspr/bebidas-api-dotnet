using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using crudEbancoDist.Data;
using crudEbancoDist8.DTOs;
using crudEbancoDist8.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit.Abstractions;

namespace crudEbancoDist8.IntegrationTests;

public sealed class RowVersionPersistenceTests(ITestOutputHelper output)
{
    private const string SqlFixture = "CDB_ADMIN_TEST_SQL";
    private const string PreviousMigration = "20261118193740_AddDescriptionToBebidas";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public void EntityAndWriteDtoJsonDoNotExposeOrAcceptRowVersion()
    {
        const string body = """{"name":"Teste","rowVersion":"AQIDBAUGBwg="}""";
        var category = JsonSerializer.Deserialize<Categoria>(body, WebJson)!;
        var drink = JsonSerializer.Deserialize<Bebidas>(body, WebJson)!;
        Assert.Empty(category.RowVersion);
        Assert.Empty(drink.RowVersion);

        using var categoryJson = JsonDocument.Parse(JsonSerializer.Serialize(category, WebJson));
        Assert.Equal(new[] { "bebidas", "id", "name" },
            categoryJson.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.DoesNotContain("rowVersion", JsonSerializer.Serialize(drink, WebJson));
        foreach (var dto in new[] { typeof(CreateBebidaDto), typeof(UpdateBebidaDto), typeof(ReadBebidaDto),
                     typeof(CreateCategoriasDto), typeof(UpdateCategoriasDto), typeof(ReadCategoriasDto) })
            Assert.Null(dto.GetProperty(nameof(Bebidas.RowVersion)));
    }

    [SqlFact]
    public async Task AdditiveMigrationGeneratesVersionsAndPreservesExistingCatalog()
    {
        await using var db = await OpenFixtureAsync("CdbRowVersionMigration_", PreviousMigration);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO dbo.Categorias (Name) VALUES (N'Fixture Beer'), (N'Fixture Soda');
            INSERT INTO dbo.Bebidas (Name, Description, Price, Quantity, CategoryId, ImageUrl, ImagePublicId)
            SELECT N'Fixture Lager', N'Original description', 19.75, 12, Id,
                   N'https://example.test/fixture.jpg', N'fixture/lager'
            FROM dbo.Categorias WHERE Name = N'Fixture Beer';
            INSERT INTO dbo.Bebidas (Name, Description, Price, Quantity, CategoryId, ImageUrl, ImagePublicId)
            SELECT N'Fixture Cola', NULL, 4.50, 31, Id, NULL, NULL
            FROM dbo.Categorias WHERE Name = N'Fixture Soda';
            """);
        const string categories = "SELECT Id, Name FROM dbo.Categorias ORDER BY Id";
        const string drinks = """
            SELECT b.Id, b.Name, b.Description, b.Price, b.Quantity, b.CategoryId, c.Name AS CategoryName,
                   b.ImageUrl, b.ImagePublicId
            FROM dbo.Bebidas AS b LEFT JOIN dbo.Categorias AS c ON c.Id = b.CategoryId ORDER BY b.Id
            """;
        const string catalogConstraints = """
            SELECT 1 AS Kind, OBJECT_NAME(i.object_id) AS TableName, i.name AS Name,
                   CONCAT(i.type, ':', i.is_unique, ':', i.is_primary_key) AS Definition
            FROM sys.indexes AS i
            WHERE i.object_id IN (OBJECT_ID(N'dbo.Bebidas'), OBJECT_ID(N'dbo.Categorias'))
            UNION ALL
            SELECT 2, OBJECT_NAME(f.parent_object_id), f.name,
                   CONCAT(OBJECT_NAME(f.referenced_object_id), ':', f.delete_referential_action, ':', f.is_disabled)
            FROM sys.foreign_keys AS f WHERE f.parent_object_id = OBJECT_ID(N'dbo.Bebidas')
            ORDER BY Kind, TableName, Name
            """;
        var beforeCategories = await ReadRowsAsync(db, categories);
        var beforeDrinks = await ReadRowsAsync(db, drinks);
        var beforeConstraints = await ReadRowsAsync(db, catalogConstraints);
        Assert.Equal(2, beforeCategories.Length);
        Assert.Equal(2, beforeDrinks.Length);

        var started = Stopwatch.GetTimestamp();
        await db.Database.MigrateAsync();
        var elapsed = Stopwatch.GetElapsedTime(started);

        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(beforeCategories, await ReadRowsAsync(db, categories));
        Assert.Equal(beforeDrinks, await ReadRowsAsync(db, drinks));
        Assert.Equal(beforeConstraints, await ReadRowsAsync(db, catalogConstraints));
        Assert.All(await db.Categorias.ToListAsync(), category => Assert.Equal(8, category.RowVersion.Length));
        Assert.All(await db.Bebidas.ToListAsync(), drink => Assert.Equal(8, drink.RowVersion.Length));
        output.WriteLine($"Migration: {elapsed.TotalMilliseconds:F0} ms; 2 bebidas, 2 categorias, dados e constraints preservados.");
    }

    [SqlFact]
    public async Task NewRowsReceiveVersionsAndCurrentVersionAllowsUpdate()
    {
        await using var db = await OpenFixtureAsync();
        var (drink, category) = await InsertAsync(db);
        Assert.Equal(8, drink.RowVersion.Length);
        Assert.Equal(8, category.RowVersion.Length);
        var drinkVersion = drink.RowVersion.ToArray();
        var categoryVersion = category.RowVersion.ToArray();

        db.Entry(drink).Property(item => item.RowVersion).OriginalValue = drinkVersion;
        drink.Price = 11.50m;
        category.Name = "Category changed";
        await db.SaveChangesAsync();

        Assert.False(drinkVersion.SequenceEqual(drink.RowVersion));
        Assert.False(categoryVersion.SequenceEqual(category.RowVersion));
        await using var read = new AppDbContext(CopyOptions(db));
        var persisted = await read.Bebidas.AsNoTracking().Include(item => item.Category).SingleAsync();
        Assert.Equal(11.50m, persisted.Price);
        Assert.Equal("Category changed", persisted.Category.Name);
        Assert.Equal(drink.RowVersion, persisted.RowVersion);
    }

    [SqlFact]
    public async Task TwoIndependentContextsReadSameVersionAndOnlyOneUpdateWins()
    {
        await using var first = await OpenFixtureAsync();
        var (drink, _) = await InsertAsync(first);
        await using var second = new AppDbContext(CopyOptions(first));
        var stale = await second.Bebidas.SingleAsync();
        Assert.Equal(drink.RowVersion, stale.RowVersion);

        // Both operations have read before either writes. Release both saves through the same gate.
        drink.Price = 13.70m;
        stale.Quantity = 99;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Exception?> SaveAsync(AppDbContext context)
        {
            await release.Task;
            return await Record.ExceptionAsync(() => context.SaveChangesAsync());
        }
        var firstSave = SaveAsync(first);
        var secondSave = SaveAsync(second);
        release.SetResult();
        var outcomes = await Task.WhenAll(firstSave, secondSave);
        Assert.Single(outcomes, error => error is null);
        Assert.IsType<DbUpdateConcurrencyException>(Assert.Single(outcomes.Where(error => error is not null)));

        await using var read = new AppDbContext(CopyOptions(first));
        var winner = await read.Bebidas.SingleAsync();
        Assert.Equal(outcomes[0] is null ? 13.70m : 8m, winner.Price);
        Assert.Equal(outcomes[0] is null ? 4 : 99, winner.Quantity);
        Assert.Equal(outcomes[0] is null ? drink.RowVersion : stale.RowVersion, winner.RowVersion);
    }

    [SqlFact]
    public async Task PreviouslyObservedVersionCannotBeUsedAfterReload()
    {
        await using var first = await OpenFixtureAsync();
        var (drink, _) = await InsertAsync(first);
        var observed = drink.RowVersion.ToArray();
        drink.Quantity = 7;
        await first.SaveChangesAsync();

        await using var second = new AppDbContext(CopyOptions(first));
        var updated = await second.Bebidas.SingleAsync();
        second.Entry(updated).Property(item => item.RowVersion).OriginalValue = observed;
        updated.Quantity = 99;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        Assert.Equal(7, await first.Bebidas.AsNoTracking().Select(item => item.Quantity).SingleAsync());
    }

    [SqlFact]
    public async Task DeletesWithOldVersionFailAfterAnUpdateAndAfterAnotherDelete()
    {
        await using var first = await OpenFixtureAsync();
        var (drink, _) = await InsertAsync(first);
        await using var staleDelete = new AppDbContext(CopyOptions(first));
        var old = await staleDelete.Bebidas.SingleAsync();
        drink.Quantity = 6;
        await first.SaveChangesAsync();
        staleDelete.Remove(old);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => staleDelete.SaveChangesAsync());
        Assert.Equal(6, await first.Bebidas.AsNoTracking().Select(item => item.Quantity).SingleAsync());

        await using var competingDelete = new AppDbContext(CopyOptions(first));
        var sameVersion = await competingDelete.Bebidas.SingleAsync();
        first.Remove(drink);
        await first.SaveChangesAsync();
        competingDelete.Remove(sameVersion);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => competingDelete.SaveChangesAsync());
        Assert.Empty(await first.Bebidas.AsNoTracking().ToListAsync());
    }

    [SqlFact]
    public async Task CategoriesRejectStaleUpdatesAndDeletes()
    {
        await using var first = await OpenFixtureAsync();
        var category = new Categoria { Name = "Original" };
        first.Add(category);
        await first.SaveChangesAsync();
        await using var staleUpdate = new AppDbContext(CopyOptions(first));
        await using var staleDelete = new AppDbContext(CopyOptions(first));
        var update = await staleUpdate.Categorias.SingleAsync();
        var delete = await staleDelete.Categorias.SingleAsync();

        category.Name = "Winner";
        await first.SaveChangesAsync();
        update.Name = "Loser";
        staleDelete.Remove(delete);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => staleUpdate.SaveChangesAsync());
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => staleDelete.SaveChangesAsync());
        Assert.Equal("Winner", await first.Categorias.AsNoTracking().Select(item => item.Name).SingleAsync());
    }

    private static async Task<(Bebidas, Categoria)> InsertAsync(AppDbContext db)
    {
        var category = new Categoria { Name = "Fixture" };
        var drink = new Bebidas { Name = "Fixture drink", Category = category, Price = 8m, Quantity = 4 };
        db.Add(drink);
        await db.SaveChangesAsync();
        return (drink, category);
    }

    private static DbContextOptions<AppDbContext> CopyOptions(AppDbContext existing) =>
        SqlOptions(existing.Database.GetConnectionString()!);

    private static DbContextOptions<AppDbContext> SqlOptions(string connection) =>
        new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connection).Options;

    internal static async Task<AppDbContext> OpenFixtureAsync(string databasePrefix = "CdbRowVersion_",
        string? targetMigration = null)
    {
        var connection = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(SqlFixture));
        if (!Regex.IsMatch(connection.DataSource, @"\Atcp:127\.0\.0\.1,[0-9]{1,5}\z") ||
            !string.Equals(connection.InitialCatalog, "master", StringComparison.Ordinal))
            throw new InvalidOperationException("Use an isolated loopback SQL Server Developer fixture with catalog master.");

        await using (var sql = new SqlConnection(connection.ConnectionString))
        {
            await sql.OpenAsync();
            await using var command = sql.CreateCommand();
            command.CommandText = "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('Edition'));";
            if (await command.ExecuteScalarAsync() is not string edition ||
                !edition.Contains("Developer", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Use a disposable SQL Server Developer fixture.");
        }

        connection.InitialCatalog = databasePrefix + Guid.NewGuid().ToString("N");
        var db = new AppDbContext(SqlOptions(connection.ConnectionString));
        try
        {
            await db.GetService<IMigrator>().MigrateAsync(targetMigration);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private static async Task<string[]> ReadRowsAsync(AppDbContext db, string query)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = query;
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<string>();
            while (await reader.ReadAsync())
            {
                var fields = new object[reader.FieldCount];
                reader.GetValues(fields);
                rows.Add(JsonSerializer.Serialize(fields.Select(field => field is DBNull ? null : field)));
            }
            return rows.ToArray();
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    internal sealed class SqlFactAttribute : FactAttribute
    {
        public SqlFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SqlFixture)))
                Skip = $"Requires an isolated SQL Server Developer instance via {SqlFixture}.";
        }
    }
}
