using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace crudEbancoDist8.Idempotency;

internal sealed class CatalogIdempotencyMapping : IEntityTypeConfiguration<CatalogIdempotency>
{
    internal const string KeyName = "PK_CatalogIdempotency";
    internal const int UserIdLength = 450;
    internal const int LocationLength = 512;
    internal const int SnapshotBytes = 128 * 1024;
    internal const int ResourceIdsBytes = 2048;

    public void Configure(EntityTypeBuilder<CatalogIdempotency> builder)
    {
        builder.ToTable("CatalogIdempotency", table =>
        {
            table.HasCheckConstraint("CK_CatalogIdempotency_UserId",
                "length(\"UserId\") > 0 AND \"UserId\" = rtrim(\"UserId\")");
            table.HasCheckConstraint("CK_CatalogIdempotency_Hash", "octet_length(\"RequestHash\") = 32");
            table.HasCheckConstraint("CK_CatalogIdempotency_Operation", "\"Operation\" IN (1, 2, 3)");
            table.HasCheckConstraint("CK_CatalogIdempotency_Response",
                "(\"StatusCode\" IS NULL AND \"ResponseBody\" IS NULL AND \"LocationPath\" IS NULL) OR " +
                "(\"StatusCode\" IS NOT NULL AND \"StatusCode\" BETWEEN 200 AND 299 AND \"ResponseBody\" IS NOT NULL AND octet_length(\"ResponseBody\") BETWEEN 1 AND 196608)");
        });
        builder.HasKey(record => new { record.UserId, record.Operation, record.Key })
            .HasName(KeyName);
        builder.Property(record => record.UserId).HasMaxLength(UserIdLength).UseCollation("C");
        builder.Property(record => record.Operation).HasColumnType("smallint");
        builder.Property(record => record.Key).HasColumnType("uuid").ValueGeneratedNever();
        builder.Property(record => record.RequestHash).HasColumnType("bytea");
        builder.Property(record => record.HashVersion).HasColumnType("smallint");
        builder.Property(record => record.StatusCode).HasColumnType("smallint");
        builder.Property(record => record.ResponseBody).HasColumnType("text");
        builder.Property(record => record.LocationPath).HasMaxLength(LocationLength);
        builder.Property(record => record.ResourceIdsJson).HasMaxLength(ResourceIdsBytes).IsUnicode(false);
        builder.Property(record => record.ConfirmedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(record => record.ExpiresAtUtc).HasColumnType("timestamp with time zone");
        builder.HasIndex(record => record.ExpiresAtUtc).HasFilter("\"StatusCode\" IS NOT NULL");
    }
}
