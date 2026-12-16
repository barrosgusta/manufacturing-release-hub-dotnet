using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReleaseHub.Web.Migrations;

/// <inheritdoc />
public partial class _20261213073418_RecordReleaseActors : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ApprovedBySubject",
            table: "releases",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ImportedBySubject",
            table: "releases",
            type: "text",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ApprovedBySubject",
            table: "releases");

        migrationBuilder.DropColumn(
            name: "ImportedBySubject",
            table: "releases");
    }
}
