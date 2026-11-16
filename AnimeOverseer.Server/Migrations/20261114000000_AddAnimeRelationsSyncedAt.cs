using AnimeOverseer.Server.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AnimeOverseer.Server.Migrations;

/// <summary>
/// Records when each anime's franchise links were last refreshed, so the relations sync
/// can skip titles refreshed recently instead of re-fetching the whole selection.
/// </summary>
[DbContext(typeof(AnimeDbContext))]
[Migration("20261114000000_AddAnimeRelationsSyncedAt")]
public partial class AddAnimeRelationsSyncedAt : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "RelationsSyncedAt",
            table: "Animes",
            type: "TEXT",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "RelationsSyncedAt", table: "Animes");
    }
}
