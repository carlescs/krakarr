using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Krakarr.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261128180135_EpisodeFileIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Episodes_EpisodeFileId",
            table: "Episodes");

        migrationBuilder.DropIndex(
            name: "IX_EpisodeFiles_SeriesId",
            table: "EpisodeFiles");

        migrationBuilder.CreateIndex(
            name: "IX_Episodes_EpisodeFileId_EpisodeNumber",
            table: "Episodes",
            columns: new[] { "EpisodeFileId", "EpisodeNumber" });

        migrationBuilder.CreateIndex(
            name: "IX_EpisodeFiles_SeriesId_SeasonNumber",
            table: "EpisodeFiles",
            columns: new[] { "SeriesId", "SeasonNumber" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Episodes_EpisodeFileId_EpisodeNumber",
            table: "Episodes");

        migrationBuilder.DropIndex(
            name: "IX_EpisodeFiles_SeriesId_SeasonNumber",
            table: "EpisodeFiles");

        migrationBuilder.CreateIndex(
            name: "IX_Episodes_EpisodeFileId",
            table: "Episodes",
            column: "EpisodeFileId");

        migrationBuilder.CreateIndex(
            name: "IX_EpisodeFiles_SeriesId",
            table: "EpisodeFiles",
            column: "SeriesId");
    }
}
