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
                "DATALENGTH([UserId]) > 0 AND DATALENGTH([UserId]) = DATALENGTH(RTRIM([UserId]))");
            table.HasCheckConstraint("CK_CatalogIdempotency_Operation", "[Operation] IN (1, 2, 3)");
            table.HasCheckConstraint("CK_CatalogIdempotency_Response",
                "([StatusCode] IS NULL AND [ResponseBody] IS NULL AND [LocationPath] IS NULL) OR " +
                "([StatusCode] IS NOT NULL AND [StatusCode] BETWEEN 200 AND 299 AND [ResponseBody] IS NOT NULL AND DATALENGTH([ResponseBody]) BETWEEN 2 AND 131072)");
            table.HasCheckConstraint("CK_CatalogIdempotency_ExpiryUtc", "DATEPART(TZOFFSET, [ExpiresAtUtc]) = 0");
            table.HasCheckConstraint("CK_CatalogIdempotency_ConfirmedUtc", "DATEPART(TZOFFSET, [ConfirmedAtUtc]) = 0");
        });
        builder.HasKey(record => new { record.UserId, record.Operation, record.Key })
            .HasName(KeyName).IsClustered(false);
        builder.Property(record => record.UserId).HasMaxLength(UserIdLength).UseCollation("Latin1_General_100_BIN2");
        builder.Property(record => record.Operation).HasColumnType("smallint");
        builder.Property(record => record.Key).HasColumnType("uniqueidentifier").ValueGeneratedNever();
        builder.Property(record => record.RequestHash).HasColumnType("binary(32)");
        builder.Property(record => record.HashVersion).HasColumnType("tinyint");
        builder.Property(record => record.StatusCode).HasColumnType("smallint");
        builder.Property(record => record.ResponseBody).HasColumnType("nvarchar(max)");
        builder.Property(record => record.LocationPath).HasMaxLength(LocationLength);
        builder.Property(record => record.ResourceIdsJson).HasMaxLength(ResourceIdsBytes).IsUnicode(false);
        builder.Property(record => record.ConfirmedAtUtc).HasColumnType("datetimeoffset(0)");
        builder.Property(record => record.ExpiresAtUtc).HasColumnType("datetimeoffset(0)");
        builder.HasIndex(record => record.ExpiresAtUtc).HasFilter("[StatusCode] IS NOT NULL");
    }
}
