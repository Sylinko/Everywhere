using System.Collections.Concurrent;
using Everywhere.Common;
using Everywhere.Utilities;
using MessagePack;
using Microsoft.Extensions.Logging;

namespace Everywhere.Configuration;

/// <summary>
/// A robust, high-performance key-value storage which persists data to disk in a binary format using MessagePack serialization.
/// </summary>
public sealed class PersistentKeyValueStorage : IKeyValueStorage, IAsyncInitializer, IDisposable
{
    private const string PrimaryExtension = ".bin";
    private const string TempExtension = ".tmp";

    private readonly string _primaryPath;
    private readonly string _tempPath;

    private readonly ILogger<PersistentKeyValueStorage> _logger;
    private readonly ConcurrentDictionary<string, byte[]> _store = new();
    private readonly DebounceExecutor<bool, ThreadingTimerImpl> _saveExecutor;

    private readonly Lock _fileLock = new();
    private volatile bool _isDisposed;
    private volatile bool _isLoaded;
    private int _isDirty;

    public PersistentKeyValueStorage(ILogger<PersistentKeyValueStorage> logger)
    {
        _logger = logger;

        _primaryPath = Path.Combine(RuntimeConstants.WritableFolderPath, "storage" + PrimaryExtension);
        _tempPath = Path.Combine(RuntimeConstants.WritableFolderPath, "storage" + TempExtension);

        _saveExecutor = new DebounceExecutor<bool, ThreadingTimerImpl>(
            () => true,
            _ => Save(),
            TimeSpan.FromSeconds(1));
    }

    #region IAsyncInitializer

    // Loading the raw byte dictionary does not depend on Settings. Database migrations may
    // consume legacy values before Settings and network services initialize.
    /// <inheritdoc />
    static AsyncInitializerIndex IAsyncInitializer.Index => AsyncInitializerIndex.Database - 1;

    /// <inheritdoc />
    Task IAsyncInitializer.InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Load();
        _isLoaded = true;
        return Task.CompletedTask;
    }

    #endregion

    public T? Get<T>(string key, T? defaultValue = default)
    {
        if (!_store.TryGetValue(key, out var bytes)) return defaultValue;

        try
        {
            return MessagePackSerializer.Deserialize<T>(bytes);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to deserialize key {Key}", key);
        }

        return defaultValue;
    }

    public void Set<T>(string key, T? value)
    {
        if (_isDisposed) return;

        if (value == null)
        {
            Remove(key);
            return;
        }

        try
        {
            var bytes = MessagePackSerializer.Serialize(value);

            if (bytes.Length > 256 * 1024)
            {
                throw new InvalidOperationException($"Serialized data for key {key} exceeds the size limit of 256 KiB.");
            }

            if (_store.TryGetValue(key, out var existingBytes) && existingBytes.AsSpan().SequenceEqual(bytes))
            {
                return;
            }

            _store[key] = bytes;
            Interlocked.Exchange(ref _isDirty, 1);
            _saveExecutor.Trigger();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to serialize key {Key}", key);
        }
    }

    public bool Contains(string key) => _store.ContainsKey(key);

    public void Remove(string key)
    {
        if (_isDisposed) return;

        if (_store.TryRemove(key, out _))
        {
            Interlocked.Exchange(ref _isDirty, 1);
            _saveExecutor.Trigger();
        }
    }

    private void Load()
    {
        if (!File.Exists(_primaryPath)) return;

        try
        {
            using var fileStream = new FileStream(_primaryPath, FileMode.Open, FileAccess.Read, FileShare.Read);

            // Deserialize
            var loadedData = MessagePackSerializer.Deserialize<Dictionary<string, byte[]>?>(fileStream);
            if (loadedData is null) return;
            foreach (var kvp in loadedData)
            {
                _store[kvp.Key] = kvp.Value;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load storage from {Path}", _primaryPath);
        }
    }

    private void Save()
    {
        lock (_fileLock)
        {
            if (_isDisposed)
            {
                return;
            }
            SaveCore();
        }
    }

    // The caller holds _fileLock through dirty consumption, snapshot capture and replacement.
    // This prevents an older timer snapshot from overwriting the final disposal snapshot.
    private void SaveCore()
    {
        if (!_isLoaded || Interlocked.Exchange(ref _isDirty, 0) == 0)
        {
            return;
        }

        try
        {
            var snapshot = new Dictionary<string, byte[]>(_store);
            var data = MessagePackSerializer.Serialize(snapshot);

            // Write to Temp
            using (var fileStream = new FileStream(_tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fileStream.Write(data, 0, data.Length);
                fileStream.Flush(true); // Ensure written to disk
            }

            // Atomic Move: Temp -> Primary (overwrite primary)
            File.Move(_tempPath, _primaryPath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save storage");
        }
    }

    /// <summary>
    /// Stops scheduled saves, joins an in-progress writer, and flushes pending changes once.
    /// </summary>
    public void Dispose()
    {
        _saveExecutor.Dispose();
        lock (_fileLock)
        {
            if (_isDisposed)
            {
                return;
            }
            // Timer disposal does not join a callback that has already started. The file gate
            // drains it, while SaveCore bypasses only the disposed guard for this final write.
            _isDisposed = true;
            SaveCore();
        }
    }
}