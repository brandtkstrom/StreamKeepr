using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StreamKeepr.Infrastructure.Records.Migrations;

/// <inheritdoc />
public partial class _20261228203251_PerViewerViewingState : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Existing positions were shared by everyone (ADR-0025). They are set aside for the first
        // signed-in person and become the signed-out viewer's. The table is recreated rather than
        // altered: SQLite would rebuild it anyway, and EF defers rebuilds past raw SQL.
        migrationBuilder.CreateTable(
            name: "UnclaimedResumePositions",
            columns: table => new
            {
                SessionId = table.Column<string>(type: "TEXT", nullable: false),
                PositionSeconds = table.Column<double>(type: "REAL", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UnclaimedResumePositions", x => x.SessionId);
                table.ForeignKey(
                    name: "FK_UnclaimedResumePositions_Sessions_SessionId",
                    column: x => x.SessionId,
                    principalTable: "Sessions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.Sql(
            """
            INSERT INTO "UnclaimedResumePositions" ("SessionId", "PositionSeconds", "UpdatedAt")
            SELECT "SessionId", "PositionSeconds", "UpdatedAt" FROM "ResumePositions";
            """);

        migrationBuilder.DropTable(name: "ResumePositions");

        migrationBuilder.CreateTable(
            name: "ResumePositions",
            columns: table => new
            {
                ViewerKey = table.Column<string>(type: "TEXT", nullable: false),
                SessionId = table.Column<string>(type: "TEXT", nullable: false),
                PositionSeconds = table.Column<double>(type: "REAL", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ResumePositions", x => new { x.ViewerKey, x.SessionId });
                table.ForeignKey(
                    name: "FK_ResumePositions_Sessions_SessionId",
                    column: x => x.SessionId,
                    principalTable: "Sessions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        // Viewer.SignedOut's key, written out: a migration must not change when the code does.
        migrationBuilder.Sql(
            """
            INSERT INTO "ResumePositions" ("ViewerKey", "SessionId", "PositionSeconds", "UpdatedAt")
            SELECT 'signed-out', "SessionId", "PositionSeconds", "UpdatedAt" FROM "UnclaimedResumePositions";
            """);

        migrationBuilder.CreateTable(
            name: "SeenRecordings",
            columns: table => new
            {
                ViewerKey = table.Column<string>(type: "TEXT", nullable: false),
                SessionId = table.Column<string>(type: "TEXT", nullable: false),
                SeenAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SeenRecordings", x => new { x.ViewerKey, x.SessionId });
                table.ForeignKey(
                    name: "FK_SeenRecordings_Sessions_SessionId",
                    column: x => x.SessionId,
                    principalTable: "Sessions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ResumePositions_SessionId",
            table: "ResumePositions",
            column: "SessionId");

        migrationBuilder.CreateIndex(
            name: "IX_SeenRecordings_SessionId",
            table: "SeenRecordings",
            column: "SessionId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Only the shared set has a place in the old table; per-person state is lost.
        migrationBuilder.DropTable(name: "SeenRecordings");
        migrationBuilder.DropTable(name: "UnclaimedResumePositions");
        migrationBuilder.RenameTable(name: "ResumePositions", newName: "PerViewerResumePositions");

        migrationBuilder.CreateTable(
            name: "ResumePositions",
            columns: table => new
            {
                SessionId = table.Column<string>(type: "TEXT", nullable: false),
                PositionSeconds = table.Column<double>(type: "REAL", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ResumePositions", x => x.SessionId);
                table.ForeignKey(
                    name: "FK_ResumePositions_Sessions_SessionId",
                    column: x => x.SessionId,
                    principalTable: "Sessions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.Sql(
            """
            INSERT INTO "ResumePositions" ("SessionId", "PositionSeconds", "UpdatedAt")
            SELECT "SessionId", "PositionSeconds", "UpdatedAt" FROM "PerViewerResumePositions"
            WHERE "ViewerKey" = 'signed-out';
            """);

        migrationBuilder.DropTable(name: "PerViewerResumePositions");
    }
}
