using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Krakarr.Data.Sqlite.Migrations;

/// <inheritdoc />
public partial class _20261208180537_WatchedMovies : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "WatchedMovies",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                MovieId = table.Column<int>(type: "INTEGER", nullable: false),
                RequestedById = table.Column<int>(type: "INTEGER", nullable: true),
                Status = table.Column<int>(type: "INTEGER", nullable: false),
                WatchedAt = table.Column<long>(type: "INTEGER", nullable: false),
                DetectedAt = table.Column<long>(type: "INTEGER", nullable: false),
                RemindAt = table.Column<long>(type: "INTEGER", nullable: true),
                DeletionRequestedById = table.Column<int>(type: "INTEGER", nullable: true),
                DeletionRequestedAt = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WatchedMovies", x => x.Id);
                table.ForeignKey(
                    name: "FK_WatchedMovies_Movies_MovieId",
                    column: x => x.MovieId,
                    principalTable: "Movies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_WatchedMovies_Users_DeletionRequestedById",
                    column: x => x.DeletionRequestedById,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_WatchedMovies_Users_RequestedById",
                    column: x => x.RequestedById,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateIndex(
            name: "IX_WatchedMovies_DeletionRequestedById",
            table: "WatchedMovies",
            column: "DeletionRequestedById");

        migrationBuilder.CreateIndex(
            name: "IX_WatchedMovies_MovieId",
            table: "WatchedMovies",
            column: "MovieId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_WatchedMovies_RequestedById",
            table: "WatchedMovies",
            column: "RequestedById");

        migrationBuilder.CreateIndex(
            name: "IX_WatchedMovies_Status_RequestedById",
            table: "WatchedMovies",
            columns: new[] { "Status", "RequestedById" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "WatchedMovies");
    }
}
