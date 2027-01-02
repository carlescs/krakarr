using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Krakarr.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20270102161326_NotificationServiceNames : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "Type",
            table: "NotificationAgents",
            type: "character varying(32)",
            maxLength: 32,
            nullable: false,
            oldClrType: typeof(int),
            oldType: "integer");

        // The numbers became text.
        migrationBuilder.Sql("""
            UPDATE "NotificationAgents" SET "Type" = CASE "Type" WHEN '0' THEN 'webhook' WHEN '1' THEN 'discord' WHEN '2' THEN 'telegram' WHEN '3' THEN 'ntfy' WHEN '4' THEN 'gotify' END;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Older versions only know these services.
        migrationBuilder.Sql("""
            DELETE FROM "NotificationAgents" WHERE "Type" NOT IN ('webhook', 'discord', 'telegram', 'ntfy', 'gotify');
            UPDATE "NotificationAgents" SET "Type" = CASE "Type" WHEN 'webhook' THEN '0' WHEN 'discord' THEN '1' WHEN 'telegram' THEN '2' WHEN 'ntfy' THEN '3' WHEN 'gotify' THEN '4' END;
            """);
        migrationBuilder.Sql("""ALTER TABLE "NotificationAgents" ALTER COLUMN "Type" TYPE integer USING "Type"::integer;""");
    }
}
