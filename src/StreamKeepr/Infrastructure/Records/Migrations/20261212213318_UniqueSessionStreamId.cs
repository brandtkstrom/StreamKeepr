using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StreamKeepr.Infrastructure.Records.Migrations;

/// <inheritdoc />
public partial class _20261212213318_UniqueSessionStreamId : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_Sessions_Channel_StreamId",
            table: "Sessions",
            columns: new[] { "Channel", "StreamId" },
            unique: true,
            filter: "\"StreamId\" <> ''");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Sessions_Channel_StreamId",
            table: "Sessions");
    }
}
