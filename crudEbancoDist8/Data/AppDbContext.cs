using crudEbancoDist8.Models;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using crudEbancoDist8.Idempotency;

namespace crudEbancoDist.Data
{
    public class AppDbContext : IdentityDbContext<Usuario>
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) 
            : base(options)
        {
        }



        public DbSet<Bebidas> Bebidas { get; set; } = null!;

        public DbSet<Categoria> Categorias { get; set; } = null!;
        public DbSet<CatalogIdempotency> CatalogIdempotency => Set<CatalogIdempotency>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            if (Database.IsNpgsql())
                modelBuilder.HasDefaultSchema("catalog");
            modelBuilder.ApplyConfiguration(new CatalogIdempotencyMapping());

            modelBuilder.Entity<Bebidas>().Property(b => b.RowVersion).IsRowVersion();
            modelBuilder.Entity<Categoria>().Property(c => c.RowVersion).IsRowVersion();

            modelBuilder.Entity<Bebidas>()
                .Property(b => b.ImageUrl)
                .HasMaxLength(2048);

            modelBuilder.Entity<Bebidas>()
                .Property(b => b.Price)
                .HasPrecision(10, 2);

            modelBuilder.Entity<Bebidas>()
                .HasOne(b => b.Category)
                .WithMany(c => c.Bebidas)
                .HasForeignKey(b => b.CategoryId)
                .OnDelete(DeleteBehavior.Restrict);


            modelBuilder.Entity<Bebidas>()
                .Property(b => b.ImagePublicId)
                .HasMaxLength(255);
        }
    }
}
