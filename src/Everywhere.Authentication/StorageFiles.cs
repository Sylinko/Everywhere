using System.Security.Cryptography;
using System.Text;

namespace Everywhere.Authentication;

/// <summary>
/// Cooperative cross-process ownership without thread-affine mutexes.
/// </summary>
public static class StorageFiles
{
    /// <summary>
    /// Derives a stable hexadecimal file name without placing the slot key in the path.
    /// </summary>
    public static string SlotName(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>
    /// Creates a storage directory with owner-only Unix permissions; Windows inherits directory ACLs.
    /// </summary>
    public static void EnsurePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(directory, mode);
            File.SetUnixFileMode(directory, mode);
        }
    }

    /// <summary>
    /// Holds an exclusive slot lock file until disposal, with a 45-second acquisition timeout.
    /// The lease can cross asynchronous continuations and coordinates cooperating processes.
    /// </summary>
    public static async Task<IAsyncDisposable> AcquireAsync(string directory, string key, CancellationToken cancellationToken)
    {
        EnsurePrivateDirectory(directory);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var path = Path.Combine(directory, SlotName(key) + ".lock");
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None
                };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                return new FileStream(path, options);
            }
            catch (IOException)
            {
                await Task.Delay(100, timeout.Token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Flushes a sibling temporary file before atomically replacing or creating the destination.
    /// The caller must hold the slot lease and provide an existing protected parent directory.
    /// </summary>
    public static async Task ReplaceAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var file = new FileStream(temporary, options))
            {
                await file.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                file.Flush(true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(path))
            {
                File.Replace(temporary, path, null);
            }
            else
            {
                File.Move(temporary, path);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch (IOException)
            {
                // Best-effort temp cleanup; never mask the primary write/replace exception.
            }
        }
    }
}
