using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace crudEbancoDist8.Migrations
{
    /// <inheritdoc />
    public partial class AddCatalogIdempotency : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CatalogIdempotency",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Operation = table.Column<short>(type: "smallint", nullable: false),
                    Key = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequestHash = table.Column<byte[]>(type: "binary(32)", nullable: false),
                    HashVersion = table.Column<byte>(type: "tinyint", nullable: false),
                    StatusCode = table.Column<short>(type: "smallint", nullable: false),
                    ResponseBody = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    LocationPath = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset(0)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogIdempotency", x => new { x.UserId, x.Operation, x.Key })
                        .Annotation("SqlServer:Clustered", false);
                    table.CheckConstraint("CK_CatalogIdempotency_ExpiryUtc", "DATEPART(TZOFFSET, [ExpiresAtUtc]) = 0");
                    table.CheckConstraint("CK_CatalogIdempotency_Operation", "[Operation] IN (1, 2, 3)");
                    table.CheckConstraint("CK_CatalogIdempotency_Response", "[StatusCode] BETWEEN 200 AND 299 AND DATALENGTH([ResponseBody]) <= 131072");
                    table.CheckConstraint("CK_CatalogIdempotency_UserId", "DATALENGTH([UserId]) > 0 AND DATALENGTH([UserId]) = DATALENGTH(RTRIM([UserId]))");
                });

            migrationBuilder.CreateIndex(
                name: "IX_CatalogIdempotency_ExpiresAtUtc",
                table: "CatalogIdempotency",
                column: "ExpiresAtUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CatalogIdempotency");
        }
    }
}
