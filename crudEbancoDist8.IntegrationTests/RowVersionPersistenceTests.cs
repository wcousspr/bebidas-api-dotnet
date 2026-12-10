using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using crudEbancoDist.Data;
using crudEbancoDist8.DTOs;
using crudEbancoDist8.Models;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit.Abstractions;

namespace crudEbancoDist8.IntegrationTests;

public sealed class RowVersionPersistenceTests(ITestOutputHelper output)
{
    private const string SqlFixture = "CDB_TEST_POSTGRES";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public void EntityAndWriteDtoJsonDoNotExposeOrAcceptRowVersion()
    {
        const string body = """{"name":"Teste","rowVersion":"AQIDBAUGBwg="}""";
        var category = JsonSerializer.Deserialize<Categoria>(body, WebJson)!;
        var drink = JsonSerializer.Deserialize<Bebidas>(body, WebJson)!;
        Assert.Equal(0u, category.RowVersion);
        Assert.Equal(0u, drink.RowVersion);

        using var categoryJson = JsonDocument.Parse(JsonSerializer.Serialize(category, WebJson));
        Assert.Equal(new[] { "bebidas", "id", "name" },
            categoryJson.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.DoesNotContain("rowVersion", JsonSerializer.Serialize(drink, WebJson));
        foreach (var dto in new[] { typeof(CreateBebidaDto), typeof(UpdateBebidaDto), typeof(ReadBebidaDto),
                     typeof(CreateCategoriasDto), typeof(UpdateCategoriasDto), typeof(ReadCategoriasDto) })
            Assert.Null(dto.GetProperty(nameof(Bebidas.RowVersion)));
    }

    [SqlFact]
    public async Task InitialMigrationCreatesCatalogWithNativeVersionsAndConstraints()
    {
        var started = Stopwatch.GetTimestamp();
        await using var db = await OpenFixtureAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.False(db.Database.HasPendingModelChanges());
        var (drink, category) = await InsertAsync(db);
        Assert.NotEqual(0u, drink.RowVersion);
        Assert.NotEqual(0u, category.RowVersion);
        Assert.Equal(category.Id, drink.CategoryId);
        output.WriteLine($"PostgreSQL migration and first insert: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms.");
    }
    [SqlFact]
    public async Task NewRowsReceiveVersionsAndCurrentVersionAllowsUpdate()
    {
        await using var db = await OpenFixtureAsync();
        var (drink, category) = await InsertAsync(db);
        Assert.NotEqual(0u, drink.RowVersion);
        Assert.NotEqual(0u, category.RowVersion);
        var drinkVersion = drink.RowVersion;
        var categoryVersion = category.RowVersion;

        db.Entry(drink).Property(item => item.RowVersion).OriginalValue = drinkVersion;
        drink.Price = 11.50m;
        category.Name = "Category changed";
        await db.SaveChangesAsync();

        Assert.NotEqual(drinkVersion, drink.RowVersion);
        Assert.NotEqual(categoryVersion, category.RowVersion);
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
        var observed = drink.RowVersion;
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
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options;

    internal static async Task<AppDbContext> OpenFixtureAsync(string databasePrefix = "cdb_catalog_")
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(SqlFixture));
        if (connection.Host != "127.0.0.1" || connection.Database != "postgres")
            throw new InvalidOperationException("Use an isolated loopback PostgreSQL fixture with database postgres.");

        connection.Database = databasePrefix + Guid.NewGuid().ToString("N");
        var db = new AppDbContext(SqlOptions(connection.ConnectionString));
        try
        {
            await db.Database.MigrateAsync();
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }
    internal sealed class SqlFactAttribute : FactAttribute
    {
        public SqlFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SqlFixture)))
                Skip = $"Requires an isolated PostgreSQL instance via {SqlFixture}.";
        }
    }
}
