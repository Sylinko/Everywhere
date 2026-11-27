using System.Security.Cryptography;

namespace Everywhere.Modding.Toolchain;

/// <summary>
/// Describes a download mirror for a portable .NET SDK archive.
/// </summary>
/// <param name="Url">Archive download URL.</param>
/// <param name="Name">Optional mirror label.</param>
/// <param name="Priority">Priority tier (lower runs first).</param>
public sealed record SdkDownloadMirror(string Url, string? Name = null, int Priority = 0);

/// <summary>
/// Downloads and verifies .NET SDK archives for <see cref="DotNetSdkToolchain"/> without coupling to app-specific services.
/// </summary>
public interface ISdkArchiveDownloader
{
    /// <summary>
    /// Downloads a portable .NET SDK archive to <paramref name="destinationPath"/> and verifies its digest.
    /// </summary>
    Task DownloadAsync(
        string destinationPath,
        IReadOnlyList<SdkDownloadMirror> mirrors,
        long? expectedSize,
        string? sha512Hex,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// Default <see cref="ISdkArchiveDownloader"/> implementation using <see cref="HttpClient"/> and SHA-512 verification.
/// </summary>
public sealed class HttpSdkArchiveDownloader(Func<HttpClient>? httpClientFactory = null) : ISdkArchiveDownloader
{
    /// <inheritdoc />
    public async Task DownloadAsync(
        string destinationPath,
        IReadOnlyList<SdkDownloadMirror> mirrors,
        long? expectedSize,
        string? sha512Hex,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        if (mirrors.Count == 0)
        {
            throw new ArgumentException("At least one SDK mirror is required.", nameof(mirrors));
        }

        var parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        if (await IsValidFileAsync(destinationPath, expectedSize, sha512Hex, cancellationToken).ConfigureAwait(false))
        {
            progress?.Report(1d);
            return;
        }

        var partPath = destinationPath + ".part";
        Exception? lastException = null;
        var ownsClient = httpClientFactory is null;
        var httpClient = httpClientFactory?.Invoke() ?? new HttpClient();

        try
        {
            foreach (var mirror in mirrors.OrderBy(static m => m.Priority))
            {
                try
                {
                    await DownloadMirrorAsync(httpClient, mirror.Url, partPath, expectedSize, progress, cancellationToken)
                        .ConfigureAwait(false);

                    if (!await IsValidFileAsync(partPath, expectedSize, sha512Hex, cancellationToken).ConfigureAwait(false))
                    {
                        TryDelete(partPath);
                        throw new InvalidOperationException(
                            $"Downloaded .NET SDK archive failed SHA-512 verification: {Path.GetFileName(destinationPath)}.");
                    }

                    File.Move(partPath, destinationPath, overwrite: true);
                    progress?.Report(1d);
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastException = ex;
                    TryDelete(partPath);
                }
            }
        }
        finally
        {
            if (ownsClient)
            {
                httpClient.Dispose();
            }
        }

        throw new InvalidOperationException("All .NET SDK download mirrors failed.", lastException);
    }

    private static async Task DownloadMirrorAsync(
        HttpClient httpClient,
        string url,
        string partPath,
        long? expectedSize,
        IProgress<double>? progress,
        CancellationToken cancellationToken
    )
    {
        using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var totalBytes = expectedSize ?? response.Content.Headers.ContentLength;
        progress?.Report(totalBytes is > 0 ? 0d : double.NaN);

        await using var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var destinationStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None);

        var buffer = new byte[81920];
        var totalRead = 0L;

        while (true)
        {
            var read = await sourceStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;

            await destinationStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            totalRead += read;

            if (totalBytes is > 0)
            {
                progress?.Report(Math.Clamp((double)totalRead / totalBytes.Value, 0d, 1d));
            }
        }

        if (totalBytes is { } expected && totalRead < expected)
        {
            throw new IOException($"Incomplete .NET SDK download: expected {expected} bytes, received {totalRead}.");
        }
    }

    private static async Task<bool> IsValidFileAsync(
        string path,
        long? expectedSize,
        string? sha512Hex,
        CancellationToken cancellationToken
    )
    {
        var info = new FileInfo(path);
        if (!info.Exists) return false;
        if (expectedSize is { } size && info.Length != size) return false;
        if (string.IsNullOrWhiteSpace(sha512Hex)) return true;

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = await SHA512.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        var normalizedExpected = sha512Hex.StartsWith("sha512:", StringComparison.OrdinalIgnoreCase) ? sha512Hex["sha512:".Length..] : sha512Hex;
        return string.Equals(Convert.ToHexString(hash), normalizedExpected.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDelete(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Ignored: partial cleanup failure does not affect caller retry.
        }
    }
}
