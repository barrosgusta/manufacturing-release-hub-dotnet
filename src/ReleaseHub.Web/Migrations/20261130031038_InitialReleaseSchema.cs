using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReleaseHub.Web.Migrations;

/// <inheritdoc />
public partial class _20261130031038_InitialReleaseSchema : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "releases",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                AssemblyId = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                Revision = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                PlanJson = table.Column<string>(type: "jsonb", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ApprovedBy = table.Column<string>(type: "text", nullable: true),
                ApprovedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_releases", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "publish_jobs",
            columns: table => new
            {
                ReleaseId = table.Column<Guid>(type: "uuid", nullable: false),
                State = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LeaseToken = table.Column<Guid>(type: "uuid", nullable: true),
                LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                AttemptCount = table.Column<int>(type: "integer", nullable: false),
                ErpVersion = table.Column<int>(type: "integer", nullable: true),
                Error = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_publish_jobs", x => x.ReleaseId);
                table.ForeignKey(
                    name: "FK_publish_jobs_releases_ReleaseId",
                    column: x => x.ReleaseId,
                    principalTable: "releases",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "publish_attempts",
            columns: table => new
            {
                ReleaseId = table.Column<Guid>(type: "uuid", nullable: false),
                Number = table.Column<int>(type: "integer", nullable: false),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Outcome = table.Column<string>(type: "text", nullable: false),
                Detail = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_publish_attempts", x => new { x.ReleaseId, x.Number });
                table.ForeignKey(
                    name: "FK_publish_attempts_publish_jobs_ReleaseId",
                    column: x => x.ReleaseId,
                    principalTable: "publish_jobs",
                    principalColumn: "ReleaseId",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_publish_jobs_State_NextAttemptAt",
            table: "publish_jobs",
            columns: new[] { "State", "NextAttemptAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "publish_attempts");

        migrationBuilder.DropTable(
            name: "publish_jobs");

        migrationBuilder.DropTable(
            name: "releases");
    }
}
