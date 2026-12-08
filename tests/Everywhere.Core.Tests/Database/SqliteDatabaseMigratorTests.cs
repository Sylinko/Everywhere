using System.Data.Common;
using System.Diagnostics;
using Everywhere.AI.Prompts.Database;
using Everywhere.Common;
using Everywhere.Database;
using Everywhere.Statistics;
using Everywhere.Statistics.Database;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Everywhere.Core.Tests.Database;

public sealed class SqliteDatabaseMigratorTests
{
    private const string ChildDbPathEnvVar = "EVERYWHERE_TEST_LOCK_CHILD_DB_PATH";
    private const string ChildReadyFileEnvVar = "EVERYWHERE_TEST_LOCK_CHILD_READY_FILE";

    [Test]
    public async Task ChildProcess_HoldEfMigrationLock()
    {
        var dbPath = Environment.GetEnvironmentVariable(ChildDbPathEnvVar);
        var readyFilePath = Environment.GetEnvironmentVariable(ChildReadyFileEnvVar);
        if (string.IsNullOrWhiteSpace(dbPath) || string.IsNullOrWhiteSpace(readyFilePath))
        {
            return;
        }

        var interceptor = new HoldAfterLockCommitInterceptor(dbPath, readyFilePath);
        var options = new DbContextOptionsBuilder<ChatV2DbContext>()
            .UseSqlite(
                new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    ForeignKeys = true,
                    Pooling = false,
                }.ToString())
            .AddInterceptors(interceptor)
            .Options;

        await using var db = new ChatV2DbContext(options);
        await db.Database.MigrateAsync();
    }

    [Test]
    [Platform("Win,Linux,MacOsX")]
    public async Task ExecuteWithExclusiveMigrationAsync_WhenLockRowAbandonedByKilledChild_BlocksWhileAliveAndRecoversAfterKill()
    {
        using var tempDir = new TempDirectoryScope();
        var dbPath = Path.Combine(tempDir.DirectoryPath, "chat-v2.db");
        await InitializeEmptyWalDatabaseAsync(dbPath);

        var readyFilePath = Path.Combine(tempDir.DirectoryPath, "lock-committed.ready");

        var testAssemblyPath = typeof(SqliteDatabaseMigratorTests).Assembly.Location;
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("vstest");
        startInfo.ArgumentList.Add(testAssemblyPath);
        startInfo.ArgumentList.Add($"--TestCaseFilter:FullyQualifiedName~{nameof(SqliteDatabaseMigratorTests)}.{nameof(ChildProcess_HoldEfMigrationLock)}");
        startInfo.Environment[ChildDbPathEnvVar] = dbPath;
        startInfo.Environment[ChildReadyFileEnvVar] = readyFilePath;

        using var childProcess = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start child test process.");
        var stdoutTask = childProcess.StandardOutput.ReadToEndAsync();
        var stderrTask = childProcess.StandardError.ReadToEndAsync();

        try
        {
            var signaled = await WaitForReadyFileAsync(readyFilePath, childProcess, TimeSpan.FromSeconds(30));
            if (!signaled)
            {
                if (!childProcess.HasExited)
                {
                    childProcess.Kill(entireProcessTree: true);
                }

                var stdout = await stdoutTask;
                var stderr = await stderrTask;
                Assert.Fail($"Child process did not commit __EFMigrationsLock within 30s.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
            }

            Assert.That(await CountMigrationLockRowsAsync(dbPath), Is.EqualTo(1));

            var factory = CreateChatFactory(dbPath);

            // While the child process is alive holding the WAL connection, a second process must
            // fail promptly with DatabaseLockBusyException and must not delete the live owner's row.
            var busyException = await Assert.ThrowsAsync<DatabaseLockBusyException>(async () =>
                await SqliteDatabaseMigrator.ExecuteWithExclusiveMigrationAsync(
                    factory,
                    NullLogger.Instance,
                    lockAcquisitionTimeout: TimeSpan.FromMilliseconds(400)));

            Assert.That(busyException, Is.Not.Null);
            Assert.That(busyException!.DatabaseName, Is.EqualTo("chat-v2.db"));
            Assert.That(await CountMigrationLockRowsAsync(dbPath), Is.EqualTo(1));
        }
        finally
        {
            if (!childProcess.HasExited)
            {
                childProcess.Kill(entireProcessTree: true);
                await childProcess.WaitForExitAsync();
            }
        }

        // After forced termination, the abandoned row remains on disk until the next launch recovers it.
        Assert.That(await CountMigrationLockRowsAsync(dbPath), Is.EqualTo(1));

        var recoveryFactory = CreateChatFactory(dbPath);
        var initializer = (IAsyncInitializer)new ChatV2StoreInitializer(recoveryFactory, null, NullLogger<ChatV2StoreInitializer>.Instance);
        await initializer.InitializeAsync(CancellationToken.None);

        Assert.That(await CountMigrationLockRowsAsync(dbPath), Is.Zero);
        Assert.That(await ReadJournalModeAsync(dbPath), Is.EqualTo("wal"));

        // Verify pooled runtime connections work concurrently in WAL + NORMAL mode after recovery.
        await using var pooledA = await recoveryFactory.CreateDbContextAsync();
        await using var pooledB = await recoveryFactory.CreateDbContextAsync();
        Assert.That(await pooledA.StoreInfo.CountAsync(), Is.EqualTo(1));
        Assert.That(await pooledB.Chats.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task Initializers_FreshExistingPendingAndConcurrentProfiles_MigrateAndEnableWal()
    {
        using var tempDir = new TempDirectoryScope();
        var profileA = Path.Combine(tempDir.DirectoryPath, "profile-a");
        var profileB = Path.Combine(tempDir.DirectoryPath, "profile-b");
        Directory.CreateDirectory(profileA);
        Directory.CreateDirectory(profileB);

        var chatPathA = Path.Combine(profileA, "chat-v2.db");
        var chatPathB = Path.Combine(profileB, "chat-v2.db");
        var promptPath = Path.Combine(profileA, "prompt.db");
        var statisticsPath = Path.Combine(profileA, "statistics.db");

        var chatFactoryA = CreateChatFactory(chatPathA);
        var chatFactoryB = CreateChatFactory(chatPathB);
        var promptFactory = CreatePromptFactory(promptPath);
        var statisticsFactory = CreateStatisticsFactory(statisticsPath);

        var chatInitA = (IAsyncInitializer)new ChatV2StoreInitializer(chatFactoryA, null, NullLogger<ChatV2StoreInitializer>.Instance);
        var chatInitB = (IAsyncInitializer)new ChatV2StoreInitializer(chatFactoryB, null, NullLogger<ChatV2StoreInitializer>.Instance);
        var promptInit = (IAsyncInitializer)new PromptDbInitializer(promptFactory, NullLogger<PromptDbInitializer>.Instance);
        var statsInit = (IAsyncInitializer)new StatisticsDbInitializer(statisticsFactory, NullLogger<StatisticsDbInitializer>.Instance);

        await Task.WhenAll(
            chatInitA.InitializeAsync(CancellationToken.None),
            chatInitB.InitializeAsync(CancellationToken.None),
            promptInit.InitializeAsync(CancellationToken.None),
            statsInit.InitializeAsync(CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await ReadJournalModeAsync(chatPathA), Is.EqualTo("wal"));
            Assert.That(await ReadJournalModeAsync(chatPathB), Is.EqualTo("wal"));
            Assert.That(await ReadJournalModeAsync(promptPath), Is.EqualTo("wal"));
            Assert.That(await ReadJournalModeAsync(statisticsPath), Is.EqualTo("wal"));
        }

        // Second launch with existing DBs and no pending migrations uses fast path cleanly.
        await Task.WhenAll(
            chatInitA.InitializeAsync(CancellationToken.None),
            promptInit.InitializeAsync(CancellationToken.None),
            statsInit.InitializeAsync(CancellationToken.None));

        // Verify abandoned lock recovery preserves atomic legacy chat import + StoreInfo marker.
        var legacyImportDir = Path.Combine(tempDir.DirectoryPath, "legacy-import");
        Directory.CreateDirectory(legacyImportDir);
        var legacySourcePath = Path.Combine(legacyImportDir, "chat.db");
        var destChatPath = Path.Combine(legacyImportDir, "chat-v2.db");
        await CreateMinimalLegacyChatDbAsync(legacySourcePath, Guid.NewGuid());
        await SeedEmptyTableWithAbandonedLockAsync(destChatPath);

        var importFactory = CreateChatFactory(destChatPath);
        var importInit = (IAsyncInitializer)new ChatV2StoreInitializer(importFactory, legacySourcePath, NullLogger<ChatV2StoreInitializer>.Instance);
        await importInit.InitializeAsync(CancellationToken.None);

        await using var importedDb = await importFactory.CreateDbContextAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await CountMigrationLockRowsAsync(destChatPath), Is.Zero);
            Assert.That((await importedDb.StoreInfo.SingleAsync()).LegacyImportedAt, Is.Not.Null);
            Assert.That(await importedDb.Chats.CountAsync(), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task ExecuteWithExclusiveMigrationAsync_WhenCanceledDuringContention_CancelsPromptly()
    {
        using var tempDir = new TempDirectoryScope();
        var dbPath = Path.Combine(tempDir.DirectoryPath, "cancel.db");
        await InitializeEmptyWalDatabaseAsync(dbPath);

        // Hold an active WAL connection so a second connection hits SQLITE_BUSY on BEGIN EXCLUSIVE.
        await using var holder = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await holder.OpenAsync();
        await ExecuteSqlAsync(holder, "SELECT COUNT(*) FROM sqlite_master;");

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var stopwatch = Stopwatch.StartNew();

        await Assert.CatchAsync<OperationCanceledException>(async () =>
            await SqliteDatabaseMigrator.ExecuteWithExclusiveMigrationAsync(
                CreateChatFactory(dbPath),
                NullLogger.Instance,
                lockAcquisitionTimeout: TimeSpan.FromSeconds(10),
                cancellationToken: cts.Token));

        stopwatch.Stop();
        Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(3)));
    }

    [Test]
    public async Task ExecuteWithExclusiveMigrationAsync_WhenPostMigrationThrows_ReleasesExclusiveLock()
    {
        using var tempDir = new TempDirectoryScope();
        var dbPath = Path.Combine(tempDir.DirectoryPath, "failure-release.db");
        var factory = CreateChatFactory(dbPath);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await SqliteDatabaseMigrator.ExecuteWithExclusiveMigrationAsync(
                factory,
                NullLogger.Instance,
                postMigrationAsync: (_, _) => throw new InvalidOperationException("Simulated post-migration failure.")));

        // Exclusive lock must have been released on failure so subsequent initialization succeeds.
        await SqliteDatabaseMigrator.ExecuteWithExclusiveMigrationAsync(
            factory,
            NullLogger.Instance);

        await using var db = await factory.CreateDbContextAsync();
        Assert.That(await db.Chats.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task ExecuteWithExclusiveMigrationAsync_WhenTransactionSuppressedMigrationFails_PropagatesOriginalErrorWithoutForcingHistoryOrDeletingDb()
    {
        using var tempDir = new TempDirectoryScope();
        var dbPath = Path.Combine(tempDir.DirectoryPath, "suppressed-failure.db");
        var factory = CreateBrokenMigrationFactory(dbPath);

        // Apply only the first migration and create a conflicting table + abandoned lock row.
        await using (var setup = await factory.CreateDbContextAsync())
        {
            await setup.Database.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync("20261208000001_InitialBrokenSchema");
            await setup.Database.ExecuteSqlRawAsync("CREATE TABLE \"ConflictingTarget\" (\"Id\" INTEGER NOT NULL PRIMARY KEY);");
            await setup.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS \"__EFMigrationsLock\" (\"Id\" INTEGER NOT NULL CONSTRAINT \"PK___EFMigrationsLock\" PRIMARY KEY, \"Timestamp\" TEXT NOT NULL);");
            await setup.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"__EFMigrationsLock\" (\"Id\", \"Timestamp\") VALUES (1, '2026-12-08T00:00:00Z');");
        }

        var exception = await Assert.ThrowsAsync<SqliteException>(async () =>
            await SqliteDatabaseMigrator.ExecuteWithExclusiveMigrationAsync(
                factory,
                NullLogger.Instance));

        Assert.That(exception, Is.Not.Null);
        Assert.That(File.Exists(dbPath), Is.True);
        Assert.That(await CountMigrationLockRowsAsync(dbPath), Is.Zero);

        await using var verify = await factory.CreateDbContextAsync();
        var applied = (await verify.Database.GetAppliedMigrationsAsync()).ToArray();
        Assert.That(applied, Is.EqualTo(new[] { "20261208000001_InitialBrokenSchema" }));
    }

    private static IDbContextFactory<ChatV2DbContext> CreateChatFactory(string dbPath) =>
        new SimpleFactory<ChatV2DbContext>(() => new ChatV2DbContext(
            new DbContextOptionsBuilder<ChatV2DbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = dbPath, ForeignKeys = true }.ToString())
                .Options));

    private static IDbContextFactory<PromptDbContext> CreatePromptFactory(string dbPath) =>
        new SimpleFactory<PromptDbContext>(() => new PromptDbContext(
            new DbContextOptionsBuilder<PromptDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options));

    private static IDbContextFactory<StatisticsDbContext> CreateStatisticsFactory(string dbPath) =>
        new SimpleFactory<StatisticsDbContext>(() => new StatisticsDbContext(
            new DbContextOptionsBuilder<StatisticsDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options));

    private static IDbContextFactory<BrokenMigrationDbContext> CreateBrokenMigrationFactory(string dbPath) =>
        new SimpleFactory<BrokenMigrationDbContext>(() => new BrokenMigrationDbContext(
            new DbContextOptionsBuilder<BrokenMigrationDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options));

    private static async Task InitializeEmptyWalDatabaseAsync(string dbPath)
    {
        await using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await connection.OpenAsync();
        await ExecuteSqlAsync(connection, "PRAGMA journal_mode=WAL;");
    }

    private static async Task SeedEmptyTableWithAbandonedLockAsync(string dbPath)
    {
        await using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await connection.OpenAsync();
        await ExecuteSqlAsync(
            connection,
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE "__EFMigrationsLock" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK___EFMigrationsLock" PRIMARY KEY,
                "Timestamp" TEXT NOT NULL
            );
            INSERT INTO "__EFMigrationsLock" ("Id", "Timestamp") VALUES (1, '2026-12-08T00:00:00Z');
            """);
    }

    private static async Task CreateMinimalLegacyChatDbAsync(string legacyPath, Guid chatId)
    {
        await using var connection = new SqliteConnection($"Data Source={legacyPath};Pooling=False");
        await connection.OpenAsync();
        await ExecuteSqlAsync(
            connection,
            $"""
            CREATE TABLE Chats (
                Id TEXT NOT NULL PRIMARY KEY,
                Topic TEXT NULL,
                CreatedAt INTEGER NOT NULL,
                UpdatedAt INTEGER NOT NULL,
                IsDeleted INTEGER NOT NULL
            );
            CREATE TABLE Nodes (
                Id TEXT NOT NULL PRIMARY KEY,
                ChatContextId TEXT NOT NULL,
                ParentId TEXT NULL,
                ChoiceChildId TEXT NULL,
                Payload BLOB NOT NULL,
                CreatedAt INTEGER NOT NULL,
                UpdatedAt INTEGER NOT NULL,
                IsDeleted INTEGER NOT NULL
            );
            CREATE TABLE NodeBlobs (
                ChatContextId TEXT NOT NULL,
                ChatNodeId TEXT NOT NULL,
                BlobSha256 TEXT NOT NULL
            );
            CREATE TABLE Blobs (
                Sha256 TEXT NOT NULL PRIMARY KEY,
                LocalPath TEXT NOT NULL,
                MimeType TEXT NOT NULL,
                Size INTEGER NOT NULL,
                CreatedAt INTEGER NOT NULL,
                LastAccessAt INTEGER NOT NULL
            );
            INSERT INTO Chats (Id, Topic, CreatedAt, UpdatedAt, IsDeleted) VALUES ('{chatId:D}', 'Legacy topic', 1, 2, 0);
            """);
    }

    private static async Task<int> CountMigrationLockRowsAsync(string dbPath)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
        await connection.OpenAsync();

        await using var existsCommand = connection.CreateCommand();
        existsCommand.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsLock';";
        var exists = await existsCommand.ExecuteScalarAsync();
        if (exists is null || exists is DBNull)
        {
            return 0;
        }

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = "SELECT COUNT(*) FROM \"__EFMigrationsLock\";";
        return Convert.ToInt32(await countCommand.ExecuteScalarAsync());
    }

    private static async Task<string> ReadJournalModeAsync(string dbPath)
    {
        await using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? string.Empty;
    }

    private static async Task ExecuteSqlAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<bool> WaitForReadyFileAsync(string readyFilePath, Process childProcess, TimeSpan timeout)
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < timeout)
        {
            if (File.Exists(readyFilePath))
            {
                return true;
            }

            if (childProcess.HasExited)
            {
                return File.Exists(readyFilePath);
            }

            await Task.Delay(25);
        }

        return File.Exists(readyFilePath);
    }

    private sealed class HoldAfterLockCommitInterceptor(string dbPath, string readyFilePath) : DbCommandInterceptor
    {
        private int _hasTriggered;

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            MaybeHold(command);
            return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<object?> ScalarExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            object? result,
            CancellationToken cancellationToken = default)
        {
            MaybeHold(command);
            return base.ScalarExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            MaybeHold(command);
            return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }

        private void MaybeHold(DbCommand command)
        {
            if (!command.CommandText.Contains("__EFMigrationsLock", StringComparison.Ordinal) ||
                !command.CommandText.Contains("INSERT", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (Interlocked.Exchange(ref _hasTriggered, 1) != 0)
            {
                return;
            }

            // Confirm the lock row is committed and visible to a separate read-only connection
            // before signaling the parent process and parking indefinitely.
            using (var checkConnection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                }.ToString()))
            {
                checkConnection.Open();
                using var countCommand = checkConnection.CreateCommand();
                countCommand.CommandText = "SELECT COUNT(*) FROM \"__EFMigrationsLock\";";
                var count = Convert.ToInt32(countCommand.ExecuteScalar());
                if (count != 1)
                {
                    throw new InvalidOperationException($"Expected 1 committed lock row, found {count}.");
                }
            }

            var stagingPath = readyFilePath + ".tmp";
            File.WriteAllText(stagingPath, "committed");
            File.Move(stagingPath, readyFilePath, overwrite: true);
            Thread.Sleep(Timeout.Infinite);
        }
    }

    private sealed class SimpleFactory<TContext>(Func<TContext> create) : IDbContextFactory<TContext>
        where TContext : DbContext
    {
        public TContext CreateDbContext() => create();

        public ValueTask<TContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(create());
    }

    private sealed class TempDirectoryScope : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(
            Path.GetTempPath(),
            "Everywhere.Core.Tests",
            "SqliteMigrator",
            Guid.NewGuid().ToString("N"));

        public TempDirectoryScope()
        {
            Directory.CreateDirectory(DirectoryPath);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(DirectoryPath))
                {
                    Directory.Delete(DirectoryPath, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp directory cleanup.
            }
        }
    }
}

internal sealed class BrokenMigrationDbContext(DbContextOptions<BrokenMigrationDbContext> options) : DbContext(options);

[DbContext(typeof(BrokenMigrationDbContext))]
[Migration("20261208000001_InitialBrokenSchema")]
internal sealed class InitialBrokenSchemaMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("CREATE TABLE \"BaselineRows\" (\"Id\" INTEGER NOT NULL PRIMARY KEY);");
    }
}

[DbContext(typeof(BrokenMigrationDbContext))]
[Migration("20261208000002_SuppressedRebuildFailure")]
internal sealed class SuppressedRebuildFailureMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("PRAGMA foreign_keys = OFF;", suppressTransaction: true);
        migrationBuilder.Sql("CREATE TABLE \"ConflictingTarget\" (\"Id\" INTEGER NOT NULL PRIMARY KEY);", suppressTransaction: true);
        migrationBuilder.Sql("PRAGMA foreign_keys = ON;", suppressTransaction: true);
    }
}
