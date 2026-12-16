using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Krakarr.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261216171308_Transcoding : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "SkipTranscode",
            table: "Series",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "SkipTranscode",
            table: "Movies",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "TranscodeJobs",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                MovieFileId = table.Column<int>(type: "integer", nullable: true),
                EpisodeFileId = table.Column<int>(type: "integer", nullable: true),
                MovieId = table.Column<int>(type: "integer", nullable: true),
                SeriesId = table.Column<int>(type: "integer", nullable: true),
                Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                SourcePath = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                RuleName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                Status = table.Column<int>(type: "integer", nullable: false),
                Trigger = table.Column<int>(type: "integer", nullable: false),
                OwnerId = table.Column<int>(type: "integer", nullable: true),
                Queued = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Started = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Finished = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                SourceCodec = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                TargetCodec = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                Encoder = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                Hardware = table.Column<bool>(type: "boolean", nullable: false),
                SourceSize = table.Column<long>(type: "bigint", nullable: false),
                OutputSize = table.Column<long>(type: "bigint", nullable: true),
                EncodeSeconds = table.Column<double>(type: "double precision", nullable: true),
                Message = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                TempPath = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_TranscodeJobs", x => x.Id);
                table.ForeignKey(
                    name: "FK_TranscodeJobs_EpisodeFiles_EpisodeFileId",
                    column: x => x.EpisodeFileId,
                    principalTable: "EpisodeFiles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_TranscodeJobs_MovieFiles_MovieFileId",
                    column: x => x.MovieFileId,
                    principalTable: "MovieFiles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_TranscodeJobs_Movies_MovieId",
                    column: x => x.MovieId,
                    principalTable: "Movies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_TranscodeJobs_Series_SeriesId",
                    column: x => x.SeriesId,
                    principalTable: "Series",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateIndex(
            name: "IX_TranscodeJobs_EpisodeFileId",
            table: "TranscodeJobs",
            column: "EpisodeFileId");

        migrationBuilder.CreateIndex(
            name: "IX_TranscodeJobs_Finished",
            table: "TranscodeJobs",
            column: "Finished");

        migrationBuilder.CreateIndex(
            name: "IX_TranscodeJobs_MovieFileId",
            table: "TranscodeJobs",
            column: "MovieFileId");

        migrationBuilder.CreateIndex(
            name: "IX_TranscodeJobs_MovieId",
            table: "TranscodeJobs",
            column: "MovieId");

        migrationBuilder.CreateIndex(
            name: "IX_TranscodeJobs_SeriesId",
            table: "TranscodeJobs",
            column: "SeriesId");

        migrationBuilder.CreateIndex(
            name: "IX_TranscodeJobs_Status_Id",
            table: "TranscodeJobs",
            columns: new[] { "Status", "Id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "TranscodeJobs");

        migrationBuilder.DropColumn(
            name: "SkipTranscode",
            table: "Series");

        migrationBuilder.DropColumn(
            name: "SkipTranscode",
            table: "Movies");
    }
}
