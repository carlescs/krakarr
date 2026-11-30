using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Krakarr.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261130162619_DownloadAndQualityRequests : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "EpisodeNumber",
            table: "MediaRequests",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EpisodeTitle",
            table: "MediaRequests",
            type: "character varying(500)",
            maxLength: 500,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "Kind",
            table: "MediaRequests",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "MovieId",
            table: "MediaRequests",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "QualityProfileId",
            table: "MediaRequests",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "QualityProfileName",
            table: "MediaRequests",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "SeasonNumber",
            table: "MediaRequests",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "SeriesId",
            table: "MediaRequests",
            type: "integer",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_MediaRequests_MovieId",
            table: "MediaRequests",
            column: "MovieId");

        migrationBuilder.CreateIndex(
            name: "IX_MediaRequests_QualityProfileId",
            table: "MediaRequests",
            column: "QualityProfileId");

        migrationBuilder.CreateIndex(
            name: "IX_MediaRequests_SeriesId",
            table: "MediaRequests",
            column: "SeriesId");

        migrationBuilder.AddForeignKey(
            name: "FK_MediaRequests_Movies_MovieId",
            table: "MediaRequests",
            column: "MovieId",
            principalTable: "Movies",
            principalColumn: "Id",
            onDelete: ReferentialAction.SetNull);

        migrationBuilder.AddForeignKey(
            name: "FK_MediaRequests_QualityProfiles_QualityProfileId",
            table: "MediaRequests",
            column: "QualityProfileId",
            principalTable: "QualityProfiles",
            principalColumn: "Id",
            onDelete: ReferentialAction.SetNull);

        migrationBuilder.AddForeignKey(
            name: "FK_MediaRequests_Series_SeriesId",
            table: "MediaRequests",
            column: "SeriesId",
            principalTable: "Series",
            principalColumn: "Id",
            onDelete: ReferentialAction.SetNull);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_MediaRequests_Movies_MovieId",
            table: "MediaRequests");

        migrationBuilder.DropForeignKey(
            name: "FK_MediaRequests_QualityProfiles_QualityProfileId",
            table: "MediaRequests");

        migrationBuilder.DropForeignKey(
            name: "FK_MediaRequests_Series_SeriesId",
            table: "MediaRequests");

        migrationBuilder.DropIndex(
            name: "IX_MediaRequests_MovieId",
            table: "MediaRequests");

        migrationBuilder.DropIndex(
            name: "IX_MediaRequests_QualityProfileId",
            table: "MediaRequests");

        migrationBuilder.DropIndex(
            name: "IX_MediaRequests_SeriesId",
            table: "MediaRequests");

        migrationBuilder.DropColumn(
            name: "EpisodeNumber",
            table: "MediaRequests");

        migrationBuilder.DropColumn(
            name: "EpisodeTitle",
            table: "MediaRequests");

        migrationBuilder.DropColumn(
            name: "Kind",
            table: "MediaRequests");

        migrationBuilder.DropColumn(
            name: "MovieId",
            table: "MediaRequests");

        migrationBuilder.DropColumn(
            name: "QualityProfileId",
            table: "MediaRequests");

        migrationBuilder.DropColumn(
            name: "QualityProfileName",
            table: "MediaRequests");

        migrationBuilder.DropColumn(
            name: "SeasonNumber",
            table: "MediaRequests");

        migrationBuilder.DropColumn(
            name: "SeriesId",
            table: "MediaRequests");
    }
}
