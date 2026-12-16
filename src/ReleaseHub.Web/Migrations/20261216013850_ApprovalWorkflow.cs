using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ReleaseHub.Web.Migrations;

/// <inheritdoc />
public partial class _20261216013850_ApprovalWorkflow : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ImportedBy",
            table: "releases",
            type: "text",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "release_events",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                ReleaseId = table.Column<Guid>(type: "uuid", nullable: false),
                OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Action = table.Column<string>(type: "text", nullable: false),
                ActorSubject = table.Column<string>(type: "text", nullable: false),
                ActorName = table.Column<string>(type: "text", nullable: false),
                Detail = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_release_events", x => x.Id);
                table.ForeignKey(
                    name: "FK_release_events_releases_ReleaseId",
                    column: x => x.ReleaseId,
                    principalTable: "releases",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_releases_CreatedAt_Id",
            table: "releases",
            columns: new[] { "CreatedAt", "Id" });

        // Keep historical approvals intact. PostgreSQL enforces NOT VALID checks on new writes.
        migrationBuilder.Sql("""
            ALTER TABLE releases ADD CONSTRAINT ck_separate_reviewer CHECK (
                "ApprovedAt" IS NULL OR ("ImportedBySubject" IS NOT NULL AND "ApprovedBySubject" IS NOT NULL
                    AND "ImportedBySubject" <> "ApprovedBySubject")
            ) NOT VALID;

            CREATE FUNCTION prevent_release_event_changes() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'Release events are append-only';
            END;
            $$;
            CREATE TRIGGER release_events_append_only
                BEFORE UPDATE OR DELETE OR TRUNCATE ON release_events
                FOR EACH STATEMENT EXECUTE FUNCTION prevent_release_event_changes();
            """);

        migrationBuilder.CreateIndex(
            name: "IX_release_events_ReleaseId_Id",
            table: "release_events",
            columns: new[] { "ReleaseId", "Id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "release_events");
        migrationBuilder.Sql("DROP FUNCTION prevent_release_event_changes()");

        migrationBuilder.DropIndex(
            name: "IX_releases_CreatedAt_Id",
            table: "releases");

        migrationBuilder.DropCheckConstraint(
            name: "ck_separate_reviewer",
            table: "releases");

        migrationBuilder.DropColumn(
            name: "ImportedBy",
            table: "releases");
    }
}
