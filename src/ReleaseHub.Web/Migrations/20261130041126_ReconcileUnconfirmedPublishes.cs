using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReleaseHub.Web.Migrations;

/// <inheritdoc />
public partial class _20261130041126_ReconcileUnconfirmedPublishes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "HasUnconfirmedDelivery",
            table: "publish_jobs",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ReconciledAt",
            table: "publish_jobs",
            type: "timestamp with time zone",
            nullable: true);

        // Preserve uncertainty recorded before publish jobs tracked it directly.
        migrationBuilder.Sql("""
            UPDATE publish_jobs AS job
            SET "HasUnconfirmedDelivery" = TRUE
            WHERE job."State" <> 'Published'
              AND EXISTS (
                SELECT 1 FROM publish_attempts AS attempt
                WHERE attempt."ReleaseId" = job."ReleaseId"
                  AND (
                    attempt."Outcome" = 'Lease expired'
                    OR attempt."Detail" IN (
                      'ERP acknowledgement timed out.',
                      'ERP acknowledgement could not be read.',
                      'ERP acknowledgement did not match the release.',
                      'ERP connection failed before acknowledgement.',
                      'ERP returned HTTP 408.'
                    )
                    OR attempt."Detail" LIKE 'ERP returned HTTP 5__.'
                  )
              );

            UPDATE publish_jobs
            SET "State" = 'NeedsReconciliation',
                "NextAttemptAt" = CURRENT_TIMESTAMP,
                "Error" = 'The ERP may have published this revision. Checking for its receipt.'
            WHERE "State" = 'Failed' AND "HasUnconfirmedDelivery";
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            UPDATE publish_jobs
            SET "State" = 'Failed', "LeaseToken" = NULL, "LeaseUntil" = NULL,
                "Error" = 'The ERP may have published this revision. Check its receipt.'
            WHERE "State" = 'NeedsReconciliation';
            """);

        migrationBuilder.DropColumn(
            name: "HasUnconfirmedDelivery",
            table: "publish_jobs");

        migrationBuilder.DropColumn(
            name: "ReconciledAt",
            table: "publish_jobs");
    }
}
