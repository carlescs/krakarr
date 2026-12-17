using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Krakarr.Data.Sqlite.Migrations;

/// <inheritdoc />
public partial class _20261217183351_TranscodeQueuePosition : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_TranscodeJobs_Status_Id",
            table: "TranscodeJobs");

        migrationBuilder.AddColumn<long>(
            name: "Position",
            table: "TranscodeJobs",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.CreateIndex(
            name: "IX_TranscodeJobs_Status_Position_Id",
            table: "TranscodeJobs",
            columns: new[] { "Status", "Position", "Id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_TranscodeJobs_Status_Position_Id",
            table: "TranscodeJobs");

        migrationBuilder.DropColumn(
            name: "Position",
            table: "TranscodeJobs");

        migrationBuilder.CreateIndex(
            name: "IX_TranscodeJobs_Status_Id",
            table: "TranscodeJobs",
            columns: new[] { "Status", "Id" });
    }
}
