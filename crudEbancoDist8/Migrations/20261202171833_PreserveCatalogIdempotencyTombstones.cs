using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace crudEbancoDist8.Migrations
{
    /// <inheritdoc />
    public partial class PreserveCatalogIdempotencyTombstones : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CatalogIdempotency_ExpiresAtUtc",
                table: "CatalogIdempotency");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CatalogIdempotency_Response",
                table: "CatalogIdempotency");

            migrationBuilder.AlterColumn<short>(
                name: "StatusCode",
                table: "CatalogIdempotency",
                type: "smallint",
                nullable: true,
                oldClrType: typeof(short),
                oldType: "smallint");

            migrationBuilder.AlterColumn<string>(
                name: "ResponseBody",
                table: "CatalogIdempotency",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ConfirmedAtUtc",
                table: "CatalogIdempotency",
                type: "datetimeoffset(0)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResourceIdsJson",
                table: "CatalogIdempotency",
                type: "varchar(2048)",
                unicode: false,
                maxLength: 2048,
                nullable: true);

            migrationBuilder.Sql("""
                EXEC(N'
                    UPDATE ledger
                    SET ConfirmedAtUtc = DATEADD(hour, -48, ExpiresAtUtc),
                        ResourceIdsJson = CASE
                            WHEN Operation IN (1, 2) AND single.Id > 0 THEN CONCAT(''['', single.Id, '']'')
                            WHEN Operation = 3 AND batch.ValidIds = batch.TotalItems AND batch.TotalItems > 0
                                AND DATALENGTH(batch.Ids) <= 2046 THEN CONCAT(''['', batch.Ids, '']'')
                        END
                    FROM dbo.CatalogIdempotency AS ledger
                    CROSS APPLY (SELECT CASE WHEN ISJSON(ResponseBody) = 1 THEN ResponseBody ELSE N''{}'' END AS Body) AS snapshot
                    CROSS APPLY (SELECT TRY_CONVERT(int, JSON_VALUE(snapshot.Body, ''$.id'')) AS Id) AS single
                    CROSS APPLY (
                        SELECT COUNT(*) AS TotalItems, COUNT(CASE WHEN ids.Id > 0 THEN 1 END) AS ValidIds,
                            STRING_AGG(CONVERT(varchar(max), ids.Id), '','') WITHIN GROUP
                                (ORDER BY TRY_CONVERT(int, item.[key])) AS Ids
                        FROM OPENJSON(CASE WHEN Operation = 3 AND LEFT(LTRIM(snapshot.Body), 1) = N''[''
                            THEN snapshot.Body ELSE N''[]'' END) AS item
                        CROSS APPLY (SELECT TRY_CONVERT(int, JSON_VALUE(
                            CASE WHEN item.[type] = 5 THEN item.[value] ELSE N''{}'' END, ''$.id'')) AS Id) AS ids
                    ) AS batch
                ');
                """);

            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "ConfirmedAtUtc",
                table: "CatalogIdempotency",
                type: "datetimeoffset(0)",
                nullable: false,
                oldClrType: typeof(DateTimeOffset),
                oldType: "datetimeoffset(0)",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CatalogIdempotency_ExpiresAtUtc",
                table: "CatalogIdempotency",
                column: "ExpiresAtUtc",
                filter: "[StatusCode] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CatalogIdempotency_ConfirmedUtc",
                table: "CatalogIdempotency",
                sql: "DATEPART(TZOFFSET, [ConfirmedAtUtc]) = 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CatalogIdempotency_Response",
                table: "CatalogIdempotency",
                sql: "([StatusCode] IS NULL AND [ResponseBody] IS NULL AND [LocationPath] IS NULL) OR ([StatusCode] IS NOT NULL AND [StatusCode] BETWEEN 200 AND 299 AND [ResponseBody] IS NOT NULL AND DATALENGTH([ResponseBody]) BETWEEN 2 AND 131072)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Preserve the idempotency schema during application rollback.");
    }
}
