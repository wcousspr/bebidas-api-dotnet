using crudEbancoDist.Data;
using crudEbancoDist8.Models;
using Microsoft.EntityFrameworkCore;

namespace crudEbancoDist8.IntegrationTests;

// These SQLite fixtures exercise application behavior, not native SQL Server rowversion.
internal sealed class SqliteTestDbContext(DbContextOptions<AppDbContext> options) : AppDbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Bebidas>().Ignore(b => b.RowVersion);
        modelBuilder.Entity<Categoria>().Ignore(c => c.RowVersion);
    }
}
