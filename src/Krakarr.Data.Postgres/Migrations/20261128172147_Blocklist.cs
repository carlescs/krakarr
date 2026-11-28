using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Krakarr.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261128172147_Blocklist : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Blocklist",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                MovieId = table.Column<int>(type: "integer", nullable: true),
                SeriesId = table.Column<int>(type: "integer", nullable: true),
                EpisodeIds = table.Column<List<int>>(type: "integer[]", nullable: false),
                SourceTitle = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                InfoHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                Indexer = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                QualityId = table.Column<int>(type: "integer", nullable: true),
                Reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                Date = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Blocklist", x => x.Id);
                table.ForeignKey(
                    name: "FK_Blocklist_Movies_MovieId",
                    column: x => x.MovieId,
                    principalTable: "Movies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Blocklist_Series_SeriesId",
                    column: x => x.SeriesId,
                    principalTable: "Series",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Blocklist_Date",
            table: "Blocklist",
            column: "Date");

        migrationBuilder.CreateIndex(
            name: "IX_Blocklist_MovieId",
            table: "Blocklist",
            column: "MovieId");

        migrationBuilder.CreateIndex(
            name: "IX_Blocklist_SeriesId",
            table: "Blocklist",
            column: "SeriesId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Blocklist");
    }
}
