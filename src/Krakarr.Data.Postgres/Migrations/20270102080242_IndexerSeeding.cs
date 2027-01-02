using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Krakarr.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20270102080242_IndexerSeeding : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<double>(
            name: "SeedRatio",
            table: "Indexers",
            type: "double precision",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "SeedTimeMinutes",
            table: "Indexers",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "IndexerId",
            table: "Downloads",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "SeedRatio",
            table: "Indexers");

        migrationBuilder.DropColumn(
            name: "SeedTimeMinutes",
            table: "Indexers");

        migrationBuilder.DropColumn(
            name: "IndexerId",
            table: "Downloads");
    }
}
