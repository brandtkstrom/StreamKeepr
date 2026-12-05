using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StreamKeepr.Infrastructure.Records.Migrations;

/// <inheritdoc />
public partial class _20261205004404_ChatMessageHighlights : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "IsFirstMessage",
            table: "ChatMessages",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "IsHighlighted",
            table: "ChatMessages",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "IsFirstMessage",
            table: "ChatMessages");

        migrationBuilder.DropColumn(
            name: "IsHighlighted",
            table: "ChatMessages");
    }
}
