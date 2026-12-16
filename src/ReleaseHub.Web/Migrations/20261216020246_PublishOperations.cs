using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReleaseHub.Web.Migrations;

/// <inheritdoc />
public partial class _20261216020246_PublishOperations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "RecoveryVersion",
            table: "publish_jobs",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "RetryAvailableAt",
            table: "publish_jobs",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "RecoveryVersion",
            table: "publish_jobs");

        migrationBuilder.DropColumn(
            name: "RetryAvailableAt",
            table: "publish_jobs");
    }
}
