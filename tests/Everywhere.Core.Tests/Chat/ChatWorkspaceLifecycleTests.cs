using Avalonia.Headless.NUnit;
using Everywhere.Chat;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Everywhere.Core.Tests.Chat;

[TestFixture]
public sealed class ChatWorkspaceLifecycleTests
{
    [Test]
    public async Task RootChatContext_Constructor_DoesNotCreateWorkingDirectoryUntilAccessed()
    {
        var data = new ChatData();
        await using var context = new RootChatContext(data, null);

        var expectedPath = RootChatContext.GetWorkingDirectoryPath(data.Metadata);
        Assert.That(Directory.Exists(expectedPath), Is.False);
    }

    [Test]
    public async Task RootChatContext_WorkingDirectory_ReturnsPathUnderUserWorkspacesWithoutCreatingDirectory()
    {
        var data = new ChatData();
        await using var context = new RootChatContext(data, null);

        var workingDirectory = context.WorkingDirectory;
        var expectedPrefix = RuntimeConstants.GetUserFolderPath("workspaces");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(workingDirectory, Is.EqualTo(RootChatContext.GetWorkingDirectoryPath(data.Metadata)));
            Assert.That(PathUtilities.IsResolvedPathInsideDirectory(workingDirectory, expectedPrefix), Is.True);
            Assert.That(Directory.Exists(workingDirectory), Is.False);
        }
    }

    [AvaloniaTest]
    public async Task DeletePermanentlyAsync_WhenWorkspaceIsEmpty_RemovesWorkspaceAndEmptyDateDirectory()
    {
        var storage = Substitute.For<IChatContextStorage>();
        await using var manager = new ChatContextManager(
            new Settings(new ServiceCollection().BuildServiceProvider()),
            storage,
            new PersistentState(new InMemoryKeyValueStorage()),
            NullLogger<ChatContextManager>.Instance);

        // Use a dedicated UTC date so concurrent or sequential UtcNow tests cannot leave siblings in this bucket.
        var isolatedDate = new DateTimeOffset(2020, 1, 15, 0, 0, 0, TimeSpan.Zero);
        var data = new ChatData(new ChatMetadata(Guid.CreateVersion7(), isolatedDate, isolatedDate, null));
        await using var context = new RootChatContext(data, null);
        var workspaceDir = context.WorkingDirectory;
        Directory.CreateDirectory(workspaceDir);
        var dateDir = Path.GetDirectoryName(workspaceDir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dateDir, Is.Not.Null);
            Assert.That(Directory.Exists(workspaceDir), Is.True);
        }

        await manager.DeletePermanentlyAsync(data.Metadata);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(workspaceDir), Is.False);
            Assert.That(Directory.Exists(dateDir), Is.False);
        }
    }

    [AvaloniaTest]
    public async Task DeletePermanentlyAsync_WhenWorkspaceHasFiles_PreservesWorkspaceDirectory()
    {
        var storage = Substitute.For<IChatContextStorage>();
        await using var manager = new ChatContextManager(
            new Settings(new ServiceCollection().BuildServiceProvider()),
            storage,
            new PersistentState(new InMemoryKeyValueStorage()),
            NullLogger<ChatContextManager>.Instance);

        var data = new ChatData();
        await using var context = new RootChatContext(data, null);
        var workspaceDir = context.WorkingDirectory;
        Directory.CreateDirectory(workspaceDir);
        var artifactPath = Path.Combine(workspaceDir, "artifact.txt");
        await File.WriteAllTextAsync(artifactPath, "keep me");

        try
        {
            await manager.DeletePermanentlyAsync(data.Metadata);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Directory.Exists(workspaceDir), Is.True);
                Assert.That(File.Exists(artifactPath), Is.True);
            }
        }
        finally
        {
            Directory.Delete(workspaceDir, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task CleanupUnusedWorkingDirectories_AdvancesWatermarkConservativelyAroundLiveRoots()
    {
        var persistentState = new PersistentState(new InMemoryKeyValueStorage());
        var storage = Substitute.For<IChatContextStorage>();
        await using var manager = new ChatContextManager(
            new Settings(new ServiceCollection().BuildServiceProvider()),
            storage,
            persistentState,
            NullLogger<ChatContextManager>.Instance);

        var date20200110 = new DateTimeOffset(2020, 1, 10, 0, 0, 0, TimeSpan.Zero);
        var date20200112 = new DateTimeOffset(2020, 1, 12, 0, 0, 0, TimeSpan.Zero);
        var date20200113 = new DateTimeOffset(2020, 1, 13, 0, 0, 0, TimeSpan.Zero);
        var now20200115 = new DateTime(2020, 1, 15, 12, 0, 0, DateTimeKind.Utc);

        var oldEmptyData = new ChatData(new ChatMetadata(Guid.CreateVersion7(), date20200110, date20200110, null));
        var liveEmptyData = new ChatData(new ChatMetadata(Guid.CreateVersion7(), date20200112, date20200112, null));
        var newerEmptyData = new ChatData(new ChatMetadata(Guid.CreateVersion7(), date20200113, date20200113, null));

        var oldWorkspace = RootChatContext.GetWorkingDirectoryPath(oldEmptyData.Metadata);
        var liveWorkspace = RootChatContext.GetWorkingDirectoryPath(liveEmptyData.Metadata);
        var newerWorkspace = RootChatContext.GetWorkingDirectoryPath(newerEmptyData.Metadata);

        Directory.CreateDirectory(oldWorkspace);
        Directory.CreateDirectory(newerWorkspace);
        var liveRoot = ChatStorageTestExtensions.AttachRoot(manager, liveEmptyData);
        Directory.CreateDirectory(liveRoot.WorkingDirectory);

        try
        {
            manager.CleanupUnusedWorkingDirectories(now20200115);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Directory.Exists(oldWorkspace), Is.False);
                Assert.That(Directory.Exists(liveWorkspace), Is.True);
                Assert.That(Directory.Exists(newerWorkspace), Is.False);
                // Live root held 2020-01-12 incomplete, so watermark must not advance past 2020-01-11.
                Assert.That(persistentState.LastWorkspaceCleanupDateUtc, Is.EqualTo(new DateTime(2020, 1, 11, 0, 0, 0, DateTimeKind.Utc)));
            }

            // Simulate closing/detaching the live root and re-running cleanup; 2020-01-12 can now be swept.
            await manager.DeletePermanentlyAsync(liveEmptyData.Metadata);
            Directory.CreateDirectory(liveWorkspace);
            manager.CleanupUnusedWorkingDirectories(now20200115);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Directory.Exists(liveWorkspace), Is.False);
                Assert.That(persistentState.LastWorkspaceCleanupDateUtc, Is.EqualTo(new DateTime(2020, 1, 14, 0, 0, 0, DateTimeKind.Utc)));
            }
        }
        finally
        {
            foreach (var dir in new[] { oldWorkspace, liveWorkspace, newerWorkspace })
            {
                var dateDir = Path.GetDirectoryName(dir);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                if (dateDir is not null && Directory.Exists(dateDir) && !Directory.EnumerateFileSystemEntries(dateDir).Any())
                {
                    Directory.Delete(dateDir);
                }
            }
        }
    }
}
