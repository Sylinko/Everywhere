using System.Security.Cryptography;
using System.Text;
using Everywhere.Interop;

namespace Everywhere.Authentication;

/// <summary>
/// Stores large credential envelopes as AES-256-GCM authenticated ciphertext in private files,
/// keeping only a 32-byte master key in <see cref="NativeSecretStore"/>.
/// Associated data binds ciphertext to its service namespace, schema version, and slot key.
/// Callers acquire the slot lease first; the master key lease is always acquired second.
/// </summary>
public sealed class EncryptedProtectedStorage(string directory, string service, string keyName) : IProtectedStorage
{
    private const int MaximumBytes = 1_048_576;
    private const int EnvelopeHeaderBytes = 1 + 12 + 16; // version (1) + nonce (12) + tag (16)

    /// <inheritdoc />
    public Task<IAsyncDisposable> AcquireAsync(string key, CancellationToken cancellationToken) =>
        StorageFiles.AcquireAsync(directory, key, cancellationToken);

    /// <inheritdoc />
    public async Task<string?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        var path = GetPath(key);
        byte[] encoded;
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is < EnvelopeHeaderBytes or > MaximumBytes)
            {
                throw new InvalidDataException("Invalid protected envelope.");
            }

            encoded = new byte[file.Length];
            await file.ReadExactlyAsync(encoded, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        if (encoded[0] != 1)
        {
            throw new InvalidDataException("Unsupported protected envelope.");
        }

        var secret = await ReadKeyAsync(allowCreation: false, cancellationToken).ConfigureAwait(false);
        var plaintext = new byte[encoded.Length - EnvelopeHeaderBytes];
        try
        {
            using var cipher = new AesGcm(secret, 16);
            cipher.Decrypt(
                encoded.AsSpan(1, 12),
                encoded.AsSpan(EnvelopeHeaderBytes),
                encoded.AsSpan(13, 16),
                plaintext,
                AssociatedData(key));
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <inheritdoc />
    public async Task WriteAsync(string key, string value, CancellationToken cancellationToken)
    {
        StorageFiles.EnsurePrivateDirectory(directory);
        var secret = await ReadKeyAsync(allowCreation: true, cancellationToken).ConfigureAwait(false);
        var plaintext = Encoding.UTF8.GetBytes(value);
        try
        {
            if (plaintext.Length > MaximumBytes - EnvelopeHeaderBytes)
            {
                throw new InvalidDataException("Protected envelope exceeds the size limit.");
            }

            var encoded = new byte[plaintext.Length + EnvelopeHeaderBytes];
            encoded[0] = 1;
            RandomNumberGenerator.Fill(encoded.AsSpan(1, 12));
            using var cipher = new AesGcm(secret, 16);
            cipher.Encrypt(
                encoded.AsSpan(1, 12),
                plaintext,
                encoded.AsSpan(EnvelopeHeaderBytes),
                encoded.AsSpan(13, 16),
                AssociatedData(key));
            await StorageFiles.ReplaceAsync(GetPath(key), encoded, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <inheritdoc />
    /// <remarks>Removes only this envelope; the shared vault encryption key remains available to other slots.</remarks>
    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = GetPath(key);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    private string GetPath(string key) => Path.Combine(directory, StorageFiles.SlotName(key) + ".protected");

    private byte[] AssociatedData(string key) => Encoding.UTF8.GetBytes(service + ":v1:" + keyName + ":" + key);

    private async Task<byte[]> ReadKeyAsync(bool allowCreation, CancellationToken cancellationToken)
    {
        await using var ownership = await StorageFiles.AcquireAsync(directory, "__master_key__:" + keyName, cancellationToken)
            .ConfigureAwait(false);
        var encoded = await Task.Run(() => NativeSecretStore.Instance.GetSecret(service, keyName), cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(encoded))
        {
            if (!allowCreation || (Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.protected").Any()))
            {
                throw new IOException("The protected storage key is unavailable.");
            }

            var created = RandomNumberGenerator.GetBytes(32);
            try
            {
                encoded = Convert.ToBase64String(created);
                await Task.Run(() => NativeSecretStore.Instance.SetSecret(service, keyName, encoded), cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(created);
            }
        }

        var secret = Convert.FromBase64String(encoded);
        if (secret.Length != 32)
        {
            throw new InvalidDataException("Invalid protected storage key.");
        }

        return secret;
    }
}
