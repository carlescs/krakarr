using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Krakarr.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20270102082837_DirectDownloads : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DirectState",
            table: "Downloads",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SourceUrl",
            table: "Downloads",
            type: "text",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "DirectState",
            table: "Downloads");

        migrationBuilder.DropColumn(
            name: "SourceUrl",
            table: "Downloads");
    }
}
