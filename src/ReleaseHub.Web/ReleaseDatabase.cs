using Microsoft.EntityFrameworkCore;

namespace ReleaseHub;

internal static class ReleaseDatabase
{
    public static void Configure(DbContextOptionsBuilder options, IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("hubdb")
            ?? throw new InvalidOperationException("Set ConnectionStrings__hubdb to the release database.");
        options.UseNpgsql(connection, npgsql => npgsql.MigrationsAssembly(typeof(WebEntryPoint).Assembly.FullName));
    }

    public static async Task MigrateAsync(IConfiguration configuration)
    {
        var options = new DbContextOptionsBuilder<ReleaseDb>();
        Configure(options, configuration);
        await using var db = new ReleaseDb(options.Options);
        await db.Database.MigrateAsync();

        // Compose and the Azure sandbox provision this role. Keep the runtime out of schema changes
        // and grant writes only on the tables used by the portal and worker.
        if (configuration.GetValue<bool>("Database:GrantDemoAccess"))
        {
            await db.Database.ExecuteSqlRawAsync("""
                GRANT SELECT ON "__EFMigrationsHistory" TO hub_runtime;
                GRANT SELECT, INSERT ON release_events TO hub_runtime;
                GRANT SELECT, INSERT, UPDATE ON releases, publish_jobs, publish_attempts TO hub_runtime;
                """);
        }
        Console.WriteLine("Release Hub migrations applied.");
    }
}
