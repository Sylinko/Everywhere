#if DEBUG

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Everywhere.Statistics.Database;

/// <summary>
/// Design-time factory used by EF tooling when creating statistics database migrations
/// without opening application data.
/// </summary>
public class StatisticsDbContextFactory : IDesignTimeDbContextFactory<StatisticsDbContext>
{
    /// <summary>
    /// Creates a statistics context backed by an in-memory SQLite database for migration scaffolding.
    /// </summary>
    public StatisticsDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<StatisticsDbContext>();
        optionsBuilder.UseSqlite("Data Source=:memory:");
        return new StatisticsDbContext(optionsBuilder.Options);
    }
}

#endif
