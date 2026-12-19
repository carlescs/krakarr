using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Krakarr.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261219072330_TranscodeStatistics : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "TranscodeStats",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                Hour = table.Column<long>(type: "bigint", nullable: false),
                Status = table.Column<int>(type: "integer", nullable: false),
                Trigger = table.Column<int>(type: "integer", nullable: false),
                LibraryId = table.Column<int>(type: "integer", nullable: true),
                Encoder = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                Hardware = table.Column<bool>(type: "boolean", nullable: false),
                SourceCodec = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                TargetCodec = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                RuleName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                Count = table.Column<int>(type: "integer", nullable: false),
                SourceBytes = table.Column<long>(type: "bigint", nullable: false),
                OutputBytes = table.Column<long>(type: "bigint", nullable: false),
                EncodeSeconds = table.Column<double>(type: "double precision", nullable: false),
                MediaSeconds = table.Column<double>(type: "double precision", nullable: false),
                WaitSeconds = table.Column<double>(type: "double precision", nullable: false),
                MaxSavedBytes = table.Column<long>(type: "bigint", nullable: false)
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
                SUM(GREATEST(0, j."Wait")),
                MAX(CASE WHEN j."Status" = 2 AND j."OutputSize" IS NOT NULL THEN GREATEST(0, j."SourceSize" - j."OutputSize") ELSE 0 END)
            FROM (
                SELECT t.*, CAST(FLOOR(EXTRACT(EPOCH FROM t."Finished") / 3600) AS bigint) AS "Hour", EXTRACT(EPOCH FROM (t."Started" - t."Queued")) AS "Wait",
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
