using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Everywhere.Database;

/// <summary>
/// Exception thrown when an exclusive SQLite migration lock cannot be acquired because
/// another process is actively using the database.
/// </summary>
public sealed class DatabaseLockBusyException(
    string databaseName,
    string message,
    Exception innerException
) : InvalidOperationException(message, innerException)
{
    /// <summary>
    /// Gets the logical name of the database whose exclusive lock could not be acquired.
    /// </summary>
    public string DatabaseName { get; } = databaseName;
}

/// <summary>
/// Coordinates exclusive SQLite database migration using SQLite's native session locking,
/// recovering abandoned EF Core migration lock rows safely under OS-enforced mutual exclusion.
/// </summary>
public static partial class SqliteDatabaseMigrator
{
    private const int AcquisitionBusyTimeoutMilliseconds = 100;
    private const int NormalBusyTimeoutMilliseconds = 30000;
    private const int SqliteBusyErrorCode = 5;
    private const int SqliteLockedErrorCode = 6;
    private const string MigrationLockTableName = "__EFMigrationsLock";

    /// <summary>
    /// Gets the default bounded wait budget for acquiring an exclusive SQLite migration lock.
    /// </summary>
    public static TimeSpan DefaultLockAcquisitionTimeout => TimeSpan.FromSeconds(3);

    /// <summary>
    /// Migrates a SQLite <typeparamref name="TContext"/> under an exclusive non-pooled SQLite connection,
    /// clears any abandoned <c>__EFMigrationsLock</c> row once exclusivity is proven, ensures WAL mode,
    /// and optionally runs post-migration initialization before releasing the exclusive lock.
    /// </summary>
    /// <typeparam name="TContext">The EF Core context type to initialize.</typeparam>
    /// <param name="dbFactory">Factory used to construct the context with production options.</param>
    /// <param name="logger">Logger receiving stage timings and lock-recovery diagnostics.</param>
    /// <param name="postMigrationAsync">Optional post-migration hook executed while the exclusive lock is still held.</param>
    /// <param name="postLockPragmas">Optional SQLite PRAGMAs applied after acquiring exclusivity and enabling WAL.</param>
    /// <param name="lockAcquisitionTimeout">Optional override for the lock-acquisition contention timeout.</param>
    /// <param name="cancellationToken">Token used to cancel startup waiting or migration work.</param>
    public static async Task ExecuteWithExclusiveMigrationAsync<TContext>(
        IDbContextFactory<TContext> dbFactory,
        ILogger logger,
        Func<TContext, CancellationToken, Task>? postMigrationAsync = null,
        string? postLockPragmas = null,
        TimeSpan? lockAcquisitionTimeout = null,
        CancellationToken cancellationToken = default
    ) where TContext : DbContext
    {
        cancellationToken.ThrowIfCancellationRequested();
        var totalStart = Stopwatch.GetTimestamp();

        await using var dbContext = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var connectionString = dbContext.Database.GetConnectionString();
        if (!TryCreateExclusiveConnectionString(connectionString, out var exclusiveConnectionString, out var dataSourcePath))
        {
            await dbContext.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(postLockPragmas))
            {
                await dbContext.Database.ExecuteSqlRawAsync(postLockPragmas, cancellationToken).ConfigureAwait(false);
            }

            await dbContext.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
            if (postMigrationAsync is not null)
            {
                await postMigrationAsync(dbContext, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        var databaseName = Path.GetFileName(dataSourcePath);
        if (string.IsNullOrWhiteSpace(databaseName))
        {
            databaseName = typeof(TContext).Name;
        }

        var hasExistingDatabaseFile = File.Exists(dataSourcePath);

        // Drop idle pooled connections targeting this database within the current process so
        // acquiring EXCLUSIVE mode cannot contend with our own pool.
        await using (var poolHandle = new SqliteConnection(connectionString))
        {
            SqliteConnection.ClearPool(poolHandle);
        }

        // Pooling must stay disabled so disposing exclusiveConnection immediately closes the
        // native sqlite3 handle and releases PRAGMA locking_mode = EXCLUSIVE.
        await using var exclusiveConnection = new SqliteConnection(exclusiveConnectionString);
        await exclusiveConnection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await AcquireExclusiveSessionLockAsync(
                exclusiveConnection,
                databaseName,
                logger,
                lockAcquisitionTimeout ?? DefaultLockAcquisitionTimeout,
                cancellationToken)
            .ConfigureAwait(false);

        await ExecuteNonQueryAsync(
                exclusiveConnection,
                $"PRAGMA busy_timeout = {NormalBusyTimeoutMilliseconds};",
                cancellationToken)
            .ConfigureAwait(false);

        var (hasRecoveredLock, recoveredLockTimestamp) = await ClearAbandonedMigrationLockRowAsync(
                exclusiveConnection,
                cancellationToken)
            .ConfigureAwait(false);
        if (hasRecoveredLock)
        {
            logger.LogClearedAbandonedEfMigrationLockRow(databaseName, recoveredLockTimestamp);
        }

        await ExecuteNonQueryAsync(exclusiveConnection, "PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(postLockPragmas))
        {
            await ExecuteNonQueryAsync(exclusiveConnection, postLockPragmas, cancellationToken).ConfigureAwait(false);
        }

        dbContext.Database.SetDbConnection(exclusiveConnection, contextOwnsConnection: false);

        var migrationStart = Stopwatch.GetTimestamp();
        if (hasExistingDatabaseFile && !hasRecoveredLock)
        {
            var pendingMigrations = (await dbContext.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToArray();
            if (pendingMigrations.Length == 0)
            {
                logger.LogDatabaseHasNoPendingMigrations(databaseName, Stopwatch.GetElapsedTime(migrationStart).TotalMilliseconds);
            }
            else
            {
                await dbContext.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
                logger.LogAppliedPendingCountEfMigrations(pendingMigrations.Length, databaseName, Stopwatch.GetElapsedTime(migrationStart).TotalMilliseconds);
            }
        }
        else
        {
            await dbContext.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
            logger.LogAppliedEfMigrations(databaseName, Stopwatch.GetElapsedTime(migrationStart).TotalMilliseconds, hasRecoveredLock);
        }

        if (postMigrationAsync is not null)
        {
            await postMigrationAsync(dbContext, cancellationToken).ConfigureAwait(false);
        }

        logger.LogDatabaseInitializationCompleted(databaseName, Stopwatch.GetElapsedTime(totalStart).TotalMilliseconds);
    }

    private static bool TryCreateExclusiveConnectionString(
        string? connectionString,
        out string exclusiveConnectionString,
        out string dataSourcePath)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            exclusiveConnectionString = string.Empty;
            dataSourcePath = string.Empty;
            return false;
        }

        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (builder.Mode == SqliteOpenMode.Memory ||
            string.IsNullOrWhiteSpace(builder.DataSource) ||
            string.Equals(builder.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            exclusiveConnectionString = string.Empty;
            dataSourcePath = string.Empty;
            return false;
        }

        builder.Pooling = false;
        exclusiveConnectionString = builder.ToString();
        dataSourcePath = builder.DataSource;
        return true;
    }

    private static async Task AcquireExclusiveSessionLockAsync(
        SqliteConnection connection,
        string databaseName,
        ILogger logger,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var lockStart = Stopwatch.GetTimestamp();
        await ExecuteNonQueryAsync(connection, $"PRAGMA busy_timeout = {AcquisitionBusyTimeoutMilliseconds};", cancellationToken).ConfigureAwait(false);
        await ExecuteNonQueryAsync(connection, "PRAGMA locking_mode = EXCLUSIVE;", cancellationToken).ConfigureAwait(false);

        var nextBackoffMilliseconds = 50;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await ExecuteNonQueryAsync(
                        connection,
                        "BEGIN EXCLUSIVE; COMMIT;",
                        cancellationToken,
                        commandTimeoutSeconds: 1)
                    .ConfigureAwait(false);
                logger.LogAcquiredExclusiveSqliteMigrationLock(databaseName, Stopwatch.GetElapsedTime(lockStart).TotalMilliseconds);
                return;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusyErrorCode or SqliteLockedErrorCode)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var elapsed = Stopwatch.GetElapsedTime(lockStart);
                if (elapsed >= timeout)
                {
                    logger.LogTimedOutAcquiringExclusiveSqliteMigrationLock(databaseName, elapsed.TotalMilliseconds, ex.SqliteErrorCode, ex);
                    throw new DatabaseLockBusyException(
                        databaseName,
                        string.Format(LocaleKey.Database_MigrationLockBusy_ErrorMessage.I18N(), databaseName),
                        ex);
                }

                var remainingMilliseconds = Math.Max(1.0, (timeout - elapsed).TotalMilliseconds);
                var delay = TimeSpan.FromMilliseconds(Math.Min(nextBackoffMilliseconds, remainingMilliseconds));
                nextBackoffMilliseconds = Math.Min(nextBackoffMilliseconds * 2, 200);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<(bool HasRecoveredLock, string? LockTimestamp)> ClearAbandonedMigrationLockRowAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using (var tableExistsCommand = connection.CreateCommand())
        {
            tableExistsCommand.CommandText = $"SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = '{MigrationLockTableName}';";
            var exists = await tableExistsCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (exists is null or DBNull)
            {
                return (false, null);
            }
        }

        string? lockTimestamp = null;
        var hasRow = false;
        await using (var selectCommand = connection.CreateCommand())
        {
            selectCommand.CommandText = $"SELECT \"Timestamp\" FROM \"{MigrationLockTableName}\" LIMIT 1;";
            await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                hasRow = true;
                lockTimestamp = reader.IsDBNull(0) ? null : reader.GetValue(0).ToString();
            }
        }

        if (!hasRow)
        {
            return (false, null);
        }

        await ExecuteNonQueryAsync(connection, $"DELETE FROM \"{MigrationLockTableName}\";", cancellationToken).ConfigureAwait(false);
        return (true, lockTimestamp);
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken,
        int? commandTimeoutSeconds = null)
    {
        await using var command = connection.CreateCommand();
        if (commandTimeoutSeconds is { } timeoutSeconds)
        {
            command.CommandTimeout = timeoutSeconds;
        }

        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(LogLevel.Warning, "Cleared abandoned EF migration lock row for {DatabaseName} (original timestamp {LockTimestamp}) under exclusive SQLite ownership.")]
    static partial void LogClearedAbandonedEfMigrationLockRow(this ILogger logger, string databaseName, string? lockTimestamp);

    [LoggerMessage(LogLevel.Information, "{DatabaseName} has no pending migrations (checked in {ElapsedMs:F1} ms).")]
    static partial void LogDatabaseHasNoPendingMigrations(this ILogger logger, string databaseName, double elapsedMs);

    [LoggerMessage(LogLevel.Information, "Applied {PendingCount} EF migration(s) for {DatabaseName} in {ElapsedMs:F1} ms.")]
    static partial void LogAppliedPendingCountEfMigrations(this ILogger logger, int pendingCount, string databaseName, double elapsedMs);

    [LoggerMessage(LogLevel.Information, "Applied EF migrations for {DatabaseName} in {ElapsedMs:F1} ms (recoveredAbandonedLock={HasRecoveredLock}).")]
    static partial void LogAppliedEfMigrations(this ILogger logger, string databaseName, double elapsedMs, bool hasRecoveredLock);

    [LoggerMessage(LogLevel.Information, "{DatabaseName} initialization completed in {ElapsedMs:F1} ms.")]
    static partial void LogDatabaseInitializationCompleted(this ILogger logger, string databaseName, double elapsedMs);

    [LoggerMessage(LogLevel.Debug, "Acquired exclusive SQLite migration lock for {DatabaseName} in {ElapsedMs:F1} ms.")]
    static partial void LogAcquiredExclusiveSqliteMigrationLock(this ILogger logger, string databaseName, double elapsedMs);

    [LoggerMessage(LogLevel.Error, "Timed out acquiring exclusive SQLite migration lock for {DatabaseName} after {ElapsedMs:F1} ms (SQLite error {SqliteErrorCode}).")]
    static partial void LogTimedOutAcquiringExclusiveSqliteMigrationLock(this ILogger logger, string databaseName, double elapsedMs, int sqliteErrorCode, SqliteException sqliteException);
}
