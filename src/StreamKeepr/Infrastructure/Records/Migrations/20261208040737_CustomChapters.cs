using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StreamKeepr.Infrastructure.Records.Migrations;

/// <inheritdoc />
public partial class _20261208040737_CustomChapters : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "CustomChapters",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                SessionId = table.Column<string>(type: "TEXT", nullable: false),
                StartSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                Title = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CustomChapters", x => x.Id);
                table.ForeignKey(
                    name: "FK_CustomChapters_Sessions_SessionId",
                    column: x => x.SessionId,
                    principalTable: "Sessions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_CustomChapters_SessionId_StartSeconds",
            table: "CustomChapters",
            columns: new[] { "SessionId", "StartSeconds" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "CustomChapters");
    }
}
