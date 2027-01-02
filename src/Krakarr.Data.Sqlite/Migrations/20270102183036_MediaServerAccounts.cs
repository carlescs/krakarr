using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Krakarr.Data.Sqlite.Migrations;

/// <inheritdoc />
public partial class _20270102183036_MediaServerAccounts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "MediaServerAccounts",
            table: "Users",
            type: "TEXT",
            nullable: false,
            defaultValueSql: "'{}'");

        // Before the old columns go; users without a link get an empty object.
        migrationBuilder.Sql("""
            UPDATE "Users" SET "MediaServerAccounts" = json_patch('{}', json_object('jellyfin', NULLIF("JellyfinUserId", ''), 'emby', NULLIF("EmbyUserId", '')));
            """);

        migrationBuilder.DropColumn(
            name: "EmbyUserId",
            table: "Users");

        migrationBuilder.DropColumn(
            name: "JellyfinUserId",
            table: "Users");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "EmbyUserId",
            table: "Users",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "JellyfinUserId",
            table: "Users",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        // Older versions only know these two servers.
        migrationBuilder.Sql("""
            UPDATE "Users" SET "JellyfinUserId" = json_extract("MediaServerAccounts", '$.jellyfin'), "EmbyUserId" = json_extract("MediaServerAccounts", '$.emby');
            """);

        migrationBuilder.DropColumn(
            name: "MediaServerAccounts",
            table: "Users");
    }
}
