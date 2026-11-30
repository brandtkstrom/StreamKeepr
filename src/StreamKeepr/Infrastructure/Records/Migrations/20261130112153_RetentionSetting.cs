using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StreamKeepr.Infrastructure.Records.Migrations;

/// <inheritdoc />
public partial class _20261130112153_RetentionSetting : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "RetentionSettings",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false),
                Days = table.Column<int>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RetentionSettings", x => x.Id);
                table.CheckConstraint("CK_RetentionSettings_Singleton", "\"Id\" = 1");
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "RetentionSettings");
    }
}
