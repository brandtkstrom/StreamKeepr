using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StreamKeepr.Infrastructure.Records.Migrations;

/// <inheritdoc />
public partial class _20261204081232_AdBreaks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "AdBreaks",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                SessionId = table.Column<string>(type: "TEXT", nullable: false),
                Part = table.Column<int>(type: "INTEGER", nullable: false),
                DetectedAt = table.Column<long>(type: "INTEGER", nullable: false),
                AnnouncedSeconds = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AdBreaks", x => x.Id);
                table.ForeignKey(
                    name: "FK_AdBreaks_Sessions_SessionId",
                    column: x => x.SessionId,
                    principalTable: "Sessions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AdBreaks_SessionId_Part_DetectedAt",
            table: "AdBreaks",
            columns: new[] { "SessionId", "Part", "DetectedAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AdBreaks");
    }
}
