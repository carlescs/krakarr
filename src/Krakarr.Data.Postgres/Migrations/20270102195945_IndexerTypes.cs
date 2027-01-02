using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Krakarr.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20270102195945_IndexerTypes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Type",
            table: "Indexers",
            type: "character varying(32)",
            maxLength: 32,
            nullable: false,
            defaultValue: "");

        // What only Torznab and Newznab have becomes their plugin's settings. An empty path, which meant none, is "/" now: empty stands for "/api".
        migrationBuilder.Sql("""
            UPDATE "Indexers" SET
                "Type" = CASE "Protocol" WHEN 2 THEN 'newznab' ELSE 'torznab' END,
                "BaseUrl" = json_strip_nulls(json_build_object('url', "BaseUrl", 'apiPath', CASE WHEN trim(both '/ ' from "ApiPath") = '' THEN '/' ELSE "ApiPath" END, 'apiKey', nullif("ApiKey", '')))::text;
            """);

        migrationBuilder.DropColumn(
            name: "ApiKey",
            table: "Indexers");

        migrationBuilder.DropColumn(
            name: "ApiPath",
            table: "Indexers");

        migrationBuilder.DropColumn(
            name: "Protocol",
            table: "Indexers");

        migrationBuilder.RenameColumn(
            name: "BaseUrl",
            table: "Indexers",
            newName: "Settings");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Older versions only know these types.
        migrationBuilder.Sql("""
            DELETE FROM "Indexers" WHERE "Type" NOT IN ('torznab', 'newznab');
            """);

        migrationBuilder.RenameColumn(
            name: "Settings",
            table: "Indexers",
            newName: "BaseUrl");

        migrationBuilder.AddColumn<string>(
            name: "ApiKey",
            table: "Indexers",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ApiPath",
            table: "Indexers",
            type: "text",
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<int>(
            name: "Protocol",
            table: "Indexers",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.Sql("""
            UPDATE "Indexers" SET
                "Protocol" = CASE "Type" WHEN 'newznab' THEN 2 ELSE 1 END,
                "ApiPath" = CASE "BaseUrl"::json ->> 'apiPath' WHEN '/' THEN '' ELSE coalesce("BaseUrl"::json ->> 'apiPath', '/api') END,
                "ApiKey" = "BaseUrl"::json ->> 'apiKey',
                "BaseUrl" = coalesce("BaseUrl"::json ->> 'url', '');
            """);

        migrationBuilder.DropColumn(
            name: "Type",
            table: "Indexers");
    }
}
