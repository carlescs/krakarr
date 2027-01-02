using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Krakarr.Data.Sqlite.Migrations;

/// <inheritdoc />
public partial class _20270102081925_TwoFactor : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "TotpEnabledAt",
            table: "Users",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "TotpLastStep",
            table: "Users",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.AddColumn<string>(
            name: "TotpSecret",
            table: "Users",
            type: "TEXT",
            maxLength: 1000,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "UserRecoveryCodes",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                UserId = table.Column<int>(type: "INTEGER", nullable: false),
                CodeHash = table.Column<byte[]>(type: "BLOB", maxLength: 32, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserRecoveryCodes", x => x.Id);
                table.ForeignKey(
                    name: "FK_UserRecoveryCodes_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_UserRecoveryCodes_UserId",
            table: "UserRecoveryCodes",
            column: "UserId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "UserRecoveryCodes");

        migrationBuilder.DropColumn(
            name: "TotpEnabledAt",
            table: "Users");

        migrationBuilder.DropColumn(
            name: "TotpLastStep",
            table: "Users");

        migrationBuilder.DropColumn(
            name: "TotpSecret",
            table: "Users");
    }
}
