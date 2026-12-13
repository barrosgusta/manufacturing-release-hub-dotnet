using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReleaseHub.Web.Migrations;

/// <inheritdoc />
public partial class _20261213031834_PersistPublishTraceParent : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "TraceParent",
            table: "publish_jobs",
            type: "character varying(55)",
            maxLength: 55,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "TraceParent",
            table: "publish_jobs");
    }
}
