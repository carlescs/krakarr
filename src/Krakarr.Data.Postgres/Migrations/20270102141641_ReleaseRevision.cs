using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Krakarr.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20270102141641_ReleaseRevision : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "Revision",
            table: "MovieFiles",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "Revision",
            table: "EpisodeFiles",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "Revision",
            table: "Downloads",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Revision",
            table: "MovieFiles");

        migrationBuilder.DropColumn(
            name: "Revision",
            table: "EpisodeFiles");

        migrationBuilder.DropColumn(
            name: "Revision",
            table: "Downloads");
    }
}
