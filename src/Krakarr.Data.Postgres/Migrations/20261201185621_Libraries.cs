using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Krakarr.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261201185621_Libraries : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "LibraryId",
            table: "Series",
            type: "integer",
            nullable: false,
            defaultValue: 2);

        migrationBuilder.AddColumn<int>(
            name: "Numbering",
            table: "Series",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "LibraryId",
            table: "RootFolders",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "LibraryId",
            table: "Movies",
            type: "integer",
            nullable: false,
            defaultValue: 1);

        migrationBuilder.CreateTable(
            name: "Libraries",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                Name = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                MediaType = table.Column<int>(type: "integer", nullable: false),
                Icon = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                SortOrder = table.Column<int>(type: "integer", nullable: false),
                DefaultNumbering = table.Column<int>(type: "integer", nullable: false),
                SearchCategories = table.Column<string>(type: "text", nullable: false),
                DefaultQualityProfileId = table.Column<int>(type: "integer", nullable: true),
                DefaultMonitor = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Libraries", x => x.Id);
                table.ForeignKey(
                    name: "FK_Libraries_QualityProfiles_DefaultQualityProfileId",
                    column: x => x.DefaultQualityProfileId,
                    principalTable: "QualityProfiles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.InsertData(
            table: "Libraries",
            columns: new[] { "Id", "DefaultMonitor", "DefaultNumbering", "DefaultQualityProfileId", "Icon", "MediaType", "Name", "SearchCategories", "SortOrder" },
            values: new object[,]
            {
                { 1, 0, 1, null, "film", 1, "Movies", "[]", 0 },
                { 2, 0, 1, null, "tv", 2, "Series", "[]", 1 }
            });

        // Existing root folders join the seeded library of their type (ids 1 = Movie and 2 = Series match MediaType);
        // existing movies and series got theirs from the column defaults.
        migrationBuilder.Sql("UPDATE \"RootFolders\" SET \"LibraryId\" = \"MediaType\";");
        // The seeded rows set explicit ids; move the identity past them.
        migrationBuilder.Sql("SELECT setval(pg_get_serial_sequence('\"Libraries\"', 'Id'), (SELECT MAX(\"Id\") FROM \"Libraries\"));");

        migrationBuilder.CreateIndex(
            name: "IX_Series_LibraryId",
            table: "Series",
            column: "LibraryId");

        migrationBuilder.CreateIndex(
            name: "IX_RootFolders_LibraryId",
            table: "RootFolders",
            column: "LibraryId");

        migrationBuilder.CreateIndex(
            name: "IX_Movies_LibraryId",
            table: "Movies",
            column: "LibraryId");

        migrationBuilder.CreateIndex(
            name: "IX_Libraries_DefaultQualityProfileId",
            table: "Libraries",
            column: "DefaultQualityProfileId");

        migrationBuilder.CreateIndex(
            name: "IX_Libraries_Name",
            table: "Libraries",
            column: "Name",
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_Movies_Libraries_LibraryId",
            table: "Movies",
            column: "LibraryId",
            principalTable: "Libraries",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "FK_RootFolders_Libraries_LibraryId",
            table: "RootFolders",
            column: "LibraryId",
            principalTable: "Libraries",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);

        migrationBuilder.AddForeignKey(
            name: "FK_Series_Libraries_LibraryId",
            table: "Series",
            column: "LibraryId",
            principalTable: "Libraries",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_Movies_Libraries_LibraryId",
            table: "Movies");

        migrationBuilder.DropForeignKey(
            name: "FK_RootFolders_Libraries_LibraryId",
            table: "RootFolders");

        migrationBuilder.DropForeignKey(
            name: "FK_Series_Libraries_LibraryId",
            table: "Series");

        migrationBuilder.DropTable(
            name: "Libraries");

        migrationBuilder.DropIndex(
            name: "IX_Series_LibraryId",
            table: "Series");

        migrationBuilder.DropIndex(
            name: "IX_RootFolders_LibraryId",
            table: "RootFolders");

        migrationBuilder.DropIndex(
            name: "IX_Movies_LibraryId",
            table: "Movies");

        migrationBuilder.DropColumn(
            name: "LibraryId",
            table: "Series");

        migrationBuilder.DropColumn(
            name: "Numbering",
            table: "Series");

        migrationBuilder.DropColumn(
            name: "LibraryId",
            table: "RootFolders");

        migrationBuilder.DropColumn(
            name: "LibraryId",
            table: "Movies");
    }
}
