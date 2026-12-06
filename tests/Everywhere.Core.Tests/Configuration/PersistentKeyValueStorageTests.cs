using System.Runtime.CompilerServices;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Utilities;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;

namespace Everywhere.Core.Tests.Configuration;

public sealed class PersistentKeyValueStorageTests
{
    [Test]
    public async Task Dispose_WhenSetIsPending_PersistsNewAndUpdatedValues()
    {
        using var files = new StorageFiles();
        files.Seed("existing", "old value");
        using (var storage = await files.OpenAsync())
        {
            storage.Set("existing", "updated value");
            storage.Set("new", "new value");
        }

        using var reopened = await files.OpenAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Get<string>("existing"), Is.EqualTo("updated value"));
            Assert.That(reopened.Get<string>("new"), Is.EqualTo("new value"));
        }
    }

    [Test]
    public async Task Dispose_WhenRemoveIsPending_PersistsDeletionAndRetainsOtherKeys()
    {
        using var files = new StorageFiles();
        files.Seed("removed", "old value");
        using (var storage = await files.OpenAsync())
        {
            storage.Remove("removed");
        }

        using var reopened = await files.OpenAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Contains("removed"), Is.False);
            Assert.That(reopened.Get<string>("unchanged"), Is.EqualTo("retained"));
        }
    }

    [Test]
    public async Task Dispose_WhenSaveIsInProgress_JoinsWriterAndPersistsLatestSnapshot()
    {
        using var files = new StorageFiles();
        using var storage = await files.OpenAsync();
        storage.Set("value", "before save");
        var (saving, disposing, hasSaveReachedGate, hasDisposeReachedGate, hasDisposeReturnedEarly) = StartOverlappingSaveAndDispose(storage);

        // Both workers finish before the owning using scope releases storage or its test files.
        await Task.WhenAll(saving, disposing).WaitAsync(TimeSpan.FromSeconds(5));
        using var reopened = await files.OpenAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasSaveReachedGate, Is.True, "The background save must be inside its write path.");
            Assert.That(hasDisposeReachedGate, Is.True, "Disposal must reach the writer boundary.");
            Assert.That(hasDisposeReturnedEarly, Is.False, "Disposal must join the in-progress save.");
            Assert.That(reopened.Get<string>("value"), Is.EqualTo("latest value"));
        }
    }

    private static (Task Saving, Task Disposing, bool HasSaveReachedGate, bool HasDisposeReachedGate, bool HasDisposeReturnedEarly)
        StartOverlappingSaveAndDispose(PersistentKeyValueStorage storage)
    {
        var saveStarted = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeStarted = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Pause the real save path at its file gate, then start disposal. A timer callback may
        // already be running when its timer is disposed; it must not outlive the final write.
        lock (FileLock(storage))
        {
            var saving = Task.Factory.StartNew(() =>
            {
                saveStarted.SetResult(Thread.CurrentThread);
                Save(storage);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var saveThread = saveStarted.Task.GetAwaiter().GetResult();
            var hasSaveReachedGate = SpinWait.SpinUntil(
                () => (saveThread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                TimeSpan.FromSeconds(5));

            storage.Set("value", "latest value");
            var disposing = Task.Factory.StartNew(() =>
            {
                disposeStarted.SetResult(Thread.CurrentThread);
                storage.Dispose();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var disposeThread = disposeStarted.Task.GetAwaiter().GetResult();
            var hasDisposeReachedGate = SpinWait.SpinUntil(
                () => disposing.IsCompleted || (disposeThread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                TimeSpan.FromSeconds(5));
            return (saving, disposing, hasSaveReachedGate, hasDisposeReachedGate, disposing.IsCompleted);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_primaryPath")]
    private static extern ref string PrimaryPath(PersistentKeyValueStorage storage);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_tempPath")]
    private static extern ref string TempPath(PersistentKeyValueStorage storage);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_fileLock")]
    private static extern ref Lock FileLock(PersistentKeyValueStorage storage);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_saveExecutor")]
    private static extern ref DebounceExecutor<bool, ThreadingTimerImpl> SaveExecutor(PersistentKeyValueStorage storage);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Save")]
    private static extern void Save(PersistentKeyValueStorage storage);

    private sealed class StorageFiles : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "Everywhere-key-value-tests", Guid.NewGuid().ToString("N"));

        public StorageFiles()
        {
            Directory.CreateDirectory(_directory);
        }

        public void Seed(string key, string value)
        {
            var values = new Dictionary<string, byte[]>
            {
                [key] = MessagePackSerializer.Serialize(value),
                ["unchanged"] = MessagePackSerializer.Serialize("retained")
            };
            File.WriteAllBytes(Path.Combine(_directory, "storage.bin"), MessagePackSerializer.Serialize(values));
        }

        public async Task<PersistentKeyValueStorage> OpenAsync()
        {
            var storage = new PersistentKeyValueStorage(NullLogger<PersistentKeyValueStorage>.Instance);
            // Isolate paths before initialization without changing global runtime state or adding
            // a production constructor for tests. Hold debounce so Dispose owns the final flush.
            PrimaryPath(storage) = Path.Combine(_directory, "storage.bin");
            TempPath(storage) = Path.Combine(_directory, "storage.tmp");
            SaveExecutor(storage).Delay = TimeSpan.FromHours(1);
            await ((IAsyncInitializer)storage).InitializeAsync(CancellationToken.None);
            return storage;
        }

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}