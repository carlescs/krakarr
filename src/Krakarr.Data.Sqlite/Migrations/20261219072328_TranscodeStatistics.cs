using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Krakarr.Data.Sqlite.Migrations;

/// <inheritdoc />
public partial class _20261219072328_TranscodeStatistics : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "TranscodeStats",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Hour = table.Column<long>(type: "INTEGER", nullable: false),
                Status = table.Column<int>(type: "INTEGER", nullable: false),
                Trigger = table.Column<int>(type: "INTEGER", nullable: false),
                LibraryId = table.Column<int>(type: "INTEGER", nullable: true),
                Encoder = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                Hardware = table.Column<bool>(type: "INTEGER", nullable: false),
                SourceCodec = table.Column<string>(type: "TEXT", maxLength: 24, nullable: true),
                TargetCodec = table.Column<string>(type: "TEXT", maxLength: 24, nullable: true),
                RuleName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                Count = table.Column<int>(type: "INTEGER", nullable: false),
                SourceBytes = table.Column<long>(type: "INTEGER", nullable: false),
                OutputBytes = table.Column<long>(type: "INTEGER", nullable: false),
                EncodeSeconds = table.Column<double>(type: "REAL", nullable: false),
                MediaSeconds = table.Column<double>(type: "REAL", nullable: false),
                WaitSeconds = table.Column<double>(type: "REAL", nullable: false),
                MaxSavedBytes = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_TranscodeStats", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_TranscodeStats_Hour",
            table: "TranscodeStats",
            column: "Hour");

        // Counts the jobs already in the history, so the figures don't start from nothing. Jobs cancelled before they
        // started never ran and are left out, as the runner leaves them out from now on.
        migrationBuilder.Sql("""
            INSERT INTO "TranscodeStats" ("Hour", "Status", "Trigger", "LibraryId", "Encoder", "Hardware", "SourceCodec", "TargetCodec", "RuleName",
                "Count", "SourceBytes", "OutputBytes", "EncodeSeconds", "MediaSeconds", "WaitSeconds", "MaxSavedBytes")
            SELECT j."Hour", j."Status", j."Trigger", j."LibraryId", j."Encoder", j."Hardware", j."SourceCodec", j."TargetCodec", j."RuleName",
                COUNT(*),
                SUM(CASE WHEN j."Status" = 2 AND j."OutputSize" IS NOT NULL THEN j."SourceSize" ELSE 0 END),
                SUM(CASE WHEN j."Status" = 2 AND j."OutputSize" IS NOT NULL THEN j."OutputSize" ELSE 0 END),
                SUM(CASE WHEN j."EncodeSeconds" IS NOT NULL AND j."DurationSeconds" IS NOT NULL THEN j."EncodeSeconds" ELSE 0 END),
                SUM(CASE WHEN j."EncodeSeconds" IS NOT NULL AND j."DurationSeconds" IS NOT NULL THEN j."DurationSeconds" ELSE 0 END),
                SUM(MAX(0, j."Wait")),
                MAX(CASE WHEN j."Status" = 2 AND j."OutputSize" IS NOT NULL THEN MAX(0, j."SourceSize" - j."OutputSize") ELSE 0 END)
            FROM (
                SELECT t.*, (((t."Finished" >> 11) * 1000 - ((t."Finished" << 53) >> 53) * 600000000) - 621355968000000000) / 36000000000 AS "Hour", (((t."Started" >> 11) * 1000 - ((t."Started" << 53) >> 53) * 600000000) - ((t."Queued" >> 11) * 1000 - ((t."Queued" << 53) >> 53) * 600000000)) / 10000000.0 AS "Wait",
                    CASE WHEN t."MovieId" IS NOT NULL THEN m."LibraryId" ELSE s."LibraryId" END AS "LibraryId"
                FROM "TranscodeJobs" t
                LEFT JOIN "Movies" m ON m."Id" = t."MovieId"
                LEFT JOIN "Series" s ON s."Id" = t."SeriesId"
                WHERE t."Status" IN (2, 3, 4, 5) AND t."Finished" IS NOT NULL AND t."Started" IS NOT NULL
            ) j
            GROUP BY j."Hour", j."Status", j."Trigger", j."LibraryId", j."Encoder", j."Hardware", j."SourceCodec", j."TargetCodec", j."RuleName";
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "TranscodeStats");
    }
}
