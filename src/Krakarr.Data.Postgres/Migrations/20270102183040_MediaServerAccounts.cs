using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Krakarr.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20270102183040_MediaServerAccounts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "MediaServerAccounts",
            table: "Users",
            type: "text",
            nullable: false,
            defaultValueSql: "'{}'");

        // Before the old columns go; users without a link get an empty object.
        migrationBuilder.Sql("""
            UPDATE "Users" SET "MediaServerAccounts" = jsonb_strip_nulls(jsonb_build_object('jellyfin', NULLIF("JellyfinUserId", ''), 'emby', NULLIF("EmbyUserId", '')))::text;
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
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "JellyfinUserId",
            table: "Users",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        // Older versions only know these two servers.
        migrationBuilder.Sql("""
            UPDATE "Users" SET "JellyfinUserId" = "MediaServerAccounts"::jsonb ->> 'jellyfin', "EmbyUserId" = "MediaServerAccounts"::jsonb ->> 'emby';
            """);

        migrationBuilder.DropColumn(
            name: "MediaServerAccounts",
            table: "Users");
    }
}
