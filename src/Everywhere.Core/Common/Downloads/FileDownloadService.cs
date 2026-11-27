using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Everywhere.Common;

public sealed record FileDownloadTuningOptions(
    TimeSpan ProbeTimeout,
    TimeSpan ProbeGracePeriod,
    int ProbeSampleBytes,
    TimeSpan StallTimeout,
    long MinBytesPerSecond,
    TimeSpan LowSpeedGracePeriod,
    TimeSpan LowSpeedWindow
)
{
    public static FileDownloadTuningOptions Default { get; } = new(
        ProbeTimeout: TimeSpan.FromSeconds(3),
        ProbeGracePeriod: TimeSpan.FromMilliseconds(250),
        ProbeSampleBytes: 64 * 1024,
        StallTimeout: TimeSpan.FromSeconds(15),
        MinBytesPerSecond: 32 * 1024,
        LowSpeedGracePeriod: TimeSpan.FromSeconds(5),
        LowSpeedWindow: TimeSpan.FromSeconds(8));
}

/// <summary>
/// Downloads files with priority-grouped mirror racing, resume support, stall/low-speed aborts, and digest validation.
/// </summary>
public sealed class FileDownloadService(
    IHttpClientFactory httpClientFactory,
    ILogger<FileDownloadService> logger,
    FileDownloadTuningOptions options
) : IFileDownloadService
{
    /// <summary>
    /// Initializes a new instance of the <see cref="FileDownloadService"/> class with default tuning options.
    /// </summary>
    /// <param name="httpClientFactory"></param>
    /// <param name="logger"></param>
    public FileDownloadService(
        IHttpClientFactory httpClientFactory,
        ILogger<FileDownloadService> logger
    ) : this(httpClientFactory, logger, FileDownloadTuningOptions.Default)
    {
    }

    public async Task<string> DownloadAsync(
        FileDownloadRequest request,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        if (request.Sources.Count == 0)
        {
            throw new ArgumentException("At least one download source is required.", nameof(request));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(request.DestinationPath) ?? ".");
        var tempPath = request.DestinationPath + ".part";

        if (await IsExistingFileValidAsync(request.DestinationPath, request, cancellationToken).ConfigureAwait(false))
        {
            progress?.Report(1d);
            return request.DestinationPath;
        }

        var tempInfo = new FileInfo(tempPath);
        if (tempInfo.Exists && request.Size is { } size && tempInfo.Length > size)
        {
            tempInfo.Delete();
        }

        var resumeOffset = File.Exists(tempPath) ? new FileInfo(tempPath).Length : 0L;
        if (resumeOffset > 0 && await IsExistingFileValidAsync(tempPath, request, cancellationToken).ConfigureAwait(false))
        {
            File.Move(tempPath, request.DestinationPath, overwrite: true);
            progress?.Report(1d);
            return request.DestinationPath;
        }

        Exception? lastException = null;
        using var httpClient = httpClientFactory.CreateClient(Options.DefaultName);

        var sources = await SelectSourcesAsync(httpClient, request.Sources, cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            var hasFallbackSources = i < sources.Count - 1;
            try
            {
                await DownloadFromSourceAsync(
                        httpClient,
                        source,
                        tempPath,
                        request,
                        resumeOffset,
                        hasFallbackSources,
                        progress,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!await IsExistingFileValidAsync(tempPath, request, cancellationToken).ConfigureAwait(false))
                {
                    TryDeleteFile(tempPath, "Failed to delete invalid temp file.");
                    throw new InvalidOperationException($"Downloaded file failed validation: {Path.GetFileName(request.DestinationPath)}.");
                }

                File.Move(tempPath, request.DestinationPath, overwrite: true);
                progress?.Report(1d);
                return request.DestinationPath;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
                logger.LogWarning(ex, "Download from {SourceName} failed.", source.Name ?? source.Url);
                resumeOffset = File.Exists(tempPath) ? new FileInfo(tempPath).Length : 0L;
            }
        }

        throw new InvalidOperationException("All download sources failed.", lastException);
    }

    private async Task<IReadOnlyList<FileDownloadSource>> SelectSourcesAsync(
        HttpClient httpClient,
        IReadOnlyList<FileDownloadSource> sources,
        CancellationToken cancellationToken
    )
    {
        if (sources.Count <= 1) return sources;

        var result = new List<FileDownloadSource>(sources.Count);
        var tiers = sources
            .Select((source, index) => (Source: source, Index: index))
            .GroupBy(static item => item.Source.Priority)
            .OrderBy(static group => group.Key);

        foreach (var tier in tiers)
        {
            var tierSources = tier.ToArray();
            if (tierSources.Length == 1)
            {
                result.Add(tierSources[0].Source);
                continue;
            }

            var tierOrdered = await RaceTierSourcesAsync(httpClient, tierSources, cancellationToken).ConfigureAwait(false);
            result.AddRange(tierOrdered);
        }

        return result;
    }

    private async Task<IReadOnlyList<FileDownloadSource>> RaceTierSourcesAsync(
        HttpClient httpClient,
        IReadOnlyList<(FileDownloadSource Source, int Index)> tierSources,
        CancellationToken cancellationToken
    )
    {
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stopwatch = Stopwatch.StartNew();
        var tasks = tierSources
            .Select(item => ProbeSourceAsync(httpClient, item.Source, item.Index, probeCts.Token))
            .ToArray();

        var pending = new HashSet<Task<ProbeResult>>(tasks);
        var hasWinner = false;
        var deadline = options.ProbeTimeout;

        while (pending.Count > 0)
        {
            var remaining = deadline - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero) break;

            var whenAnyTask = Task.WhenAny(pending);
            var delayTask = Task.Delay(remaining, cancellationToken);
            var completed = await Task.WhenAny(whenAnyTask, delayTask).ConfigureAwait(false);
            if (completed != whenAnyTask) break;

            var finishedTask = await whenAnyTask.ConfigureAwait(false);
            pending.Remove(finishedTask);

            var result = await finishedTask.ConfigureAwait(false);
            if (result.IsSuccess && !hasWinner)
            {
                hasWinner = true;
                var graceDeadline = stopwatch.Elapsed + options.ProbeGracePeriod;
                if (graceDeadline < deadline)
                {
                    deadline = graceDeadline;
                }
            }
        }

        if (pending.Count > 0)
        {
            await probeCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Ignored: slower probes were cancelled intentionally by early winner cutoff.
            }
        }

        var results = new ProbeResult[tasks.Length];
        for (var i = 0; i < tasks.Length; i++)
        {
            results[i] = await tasks[i].ConfigureAwait(false);
        }

        return results
            .AsValueEnumerable()
            .OrderBy(static r => r.IsSuccess ? 0 : r.IsUntested ? 1 : 2)
            .ThenByDescending(static r => r.IsSuccess ? r.BytesPerSecond : 0d)
            .ThenBy(static r => r.IsSuccess ? r.Elapsed : TimeSpan.MaxValue)
            .ThenBy(static r => r.OriginalIndex)
            .Select(static r => r.Source)
            .ToArray();
    }

    private async Task<ProbeResult> ProbeSourceAsync(
        HttpClient httpClient,
        FileDownloadSource source,
        int originalIndex,
        CancellationToken cancellationToken
    )
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
            var sampleEnd = Math.Max(0, options.ProbeSampleBytes - 1);
            request.Headers.Range = new RangeHeaderValue(0, sampleEnd);

            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return new ProbeResult(source, originalIndex, false, false, 0d, stopwatch.Elapsed);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[Math.Min(options.ProbeSampleBytes, 16 * 1024)];
            var totalBytes = 0;
            while (totalBytes < options.ProbeSampleBytes)
            {
                var toRead = Math.Min(buffer.Length, options.ProbeSampleBytes - totalBytes);
                var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                totalBytes += read;
            }

            stopwatch.Stop();
            var elapsedSeconds = Math.Max(stopwatch.Elapsed.TotalSeconds, 1e-6);
            var bytesPerSecond = totalBytes > 0 ? totalBytes / elapsedSeconds : 0d;
            return new ProbeResult(source, originalIndex, true, false, bytesPerSecond, stopwatch.Elapsed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProbeResult(source, originalIndex, false, true, 0d, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult(source, originalIndex, false, true, 0d, stopwatch.Elapsed);
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "Download source probe failed for {Url}.", source.Url);
            return new ProbeResult(source, originalIndex, false, false, 0d, stopwatch.Elapsed);
        }
    }

    private async Task DownloadFromSourceAsync(
        HttpClient httpClient,
        FileDownloadSource source,
        string tempPath,
        FileDownloadRequest downloadRequest,
        long resumeOffset,
        bool hasFallbackSources,
        IProgress<double>? progress,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
            if (resumeOffset > 0)
            {
                request.Headers.Range = new RangeHeaderValue(resumeOffset, null);
            }

            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (resumeOffset > 0 && response.StatusCode is HttpStatusCode.OK or HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                logger.LogInformation(
                    "Source returned {StatusCode} for range resume; restarting download for {FileName}.",
                    (int)response.StatusCode,
                    Path.GetFileName(downloadRequest.DestinationPath));
                TryDeleteFile(tempPath, "Failed to delete stale partial download before restart.");
                resumeOffset = 0;
                continue;
            }

            response.EnsureSuccessStatusCode();

            var totalBytes = downloadRequest.Size ??
                (response.Content.Headers.ContentLength is { } contentLength ? contentLength + resumeOffset : null);
            progress?.Report(totalBytes is > 0 ? Math.Clamp((double)resumeOffset / totalBytes.Value, 0d, 1d) : double.NaN);

            var fileMode = resumeOffset > 0 ? FileMode.Append : FileMode.Create;
            await using var writeStream = new FileStream(tempPath, fileMode, FileAccess.Write, FileShare.None);
            await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

            var rateLimiter = downloadRequest.BytesPerSecondLimit is > 0 ?
                new TokenBucketRateLimiter(downloadRequest.BytesPerSecondLimit.Value) :
                null;
            var stallTimeout = downloadRequest.StallTimeout ?? options.StallTimeout;
            var lowSpeedMonitor = CreateLowSpeedMonitor(downloadRequest, hasFallbackSources);

            var totalBytesRead = resumeOffset;
            var buffer = new byte[81920];

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var allowed = rateLimiter is null ?
                    buffer.Length :
                    await rateLimiter.AcquireAsync(buffer.Length, cancellationToken).ConfigureAwait(false);

                var bytesRead = await ReadWithStallTimeoutAsync(
                        contentStream,
                        buffer.AsMemory(0, allowed),
                        stallTimeout,
                        source,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (bytesRead == 0) break;

                await writeStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                totalBytesRead += bytesRead;

                if (rateLimiter is not null && bytesRead < allowed)
                {
                    rateLimiter.ReturnUnused(allowed - bytesRead);
                }

                if (totalBytes is > 0)
                {
                    progress?.Report(Math.Clamp((double)totalBytesRead / totalBytes.Value, 0d, 1d));
                }

                lowSpeedMonitor?.RecordAndEnsureSpeed(bytesRead, source);
            }

            if (totalBytes is { } expectedBytes && totalBytesRead < expectedBytes)
            {
                throw new InvalidOperationException(
                    $"Download incomplete: received {totalBytesRead} of {expectedBytes} bytes for {Path.GetFileName(downloadRequest.DestinationPath)}.");
            }

            return;
        }
    }

    private static async ValueTask<int> ReadWithStallTimeoutAsync(
        Stream contentStream,
        Memory<byte> buffer,
        TimeSpan stallTimeout,
        FileDownloadSource source,
        CancellationToken cancellationToken
    )
    {
        if (stallTimeout <= TimeSpan.Zero || stallTimeout == Timeout.InfiniteTimeSpan)
        {
            return await contentStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stallCts.CancelAfter(stallTimeout);
        try
        {
            return await contentStream.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && stallCts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Download stalled for {stallTimeout.TotalSeconds:0.#}s from {source.Name ?? source.Url}.",
                ex);
        }
    }

    private LowSpeedMonitor? CreateLowSpeedMonitor(FileDownloadRequest request, bool hasFallbackSources)
    {
        if (!hasFallbackSources) return null;

        var minBytesPerSecond = request.MinBytesPerSecond ?? options.MinBytesPerSecond;
        if (minBytesPerSecond <= 0) return null;

        // Avoid aborting downloads whose speed cap intentionally sits below the low-speed threshold.
        if (request.BytesPerSecondLimit is > 0 && request.BytesPerSecondLimit.Value <= minBytesPerSecond)
        {
            return null;
        }

        var gracePeriod = request.LowSpeedGracePeriod ?? options.LowSpeedGracePeriod;
        var window = request.LowSpeedWindow ?? options.LowSpeedWindow;
        return window > TimeSpan.Zero ? new LowSpeedMonitor(minBytesPerSecond, gracePeriod, window) : null;
    }

    private void TryDeleteFile(string path, string warningMessage)
    {
        if (!File.Exists(path)) return;

        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            // Ignore cleanup failure; the next attempt or caller handles overwrite/cleanup.
            logger.LogWarning(ex, "{WarningMessage}", warningMessage);
        }
    }

    private static async Task<bool> IsExistingFileValidAsync(
        string path,
        FileDownloadRequest request,
        CancellationToken cancellationToken
    )
    {
        var fileInfo = new FileInfo(path);
        if (!fileInfo.Exists) return false;

        if (request.Size is { } size && fileInfo.Length != size)
        {
            return false;
        }

        if (request.Sha256Digest is { Length: > 0 } sha256Digest &&
            !await VerifyDigestAsync(path, sha256Digest, "sha256:", SHA256.HashDataAsync, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (request.Sha512Digest is not { Length: > 0 } sha512Digest)
        {
            return true;
        }

        return await VerifyDigestAsync(path, sha512Digest, "sha512:", SHA512.HashDataAsync, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> VerifyDigestAsync(
        string path,
        string expectedDigest,
        string prefix,
        Func<Stream, CancellationToken, ValueTask<byte[]>> hashAsync,
        CancellationToken cancellationToken
    )
    {
        await using var fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = await hashAsync(fileStream, cancellationToken).ConfigureAwait(false);
        var actualDigest = Convert.ToHexString(hash);
        var normalizedExpected = expectedDigest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ?
            expectedDigest[prefix.Length..] :
            expectedDigest;
        return string.Equals(actualDigest, normalizedExpected, StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct ProbeResult(
        FileDownloadSource Source,
        int OriginalIndex,
        bool IsSuccess,
        bool IsUntested,
        double BytesPerSecond,
        TimeSpan Elapsed
    );

    private sealed class LowSpeedMonitor(long minBytesPerSecond, TimeSpan gracePeriod, TimeSpan window)
    {
        private readonly long _startTimestamp = Stopwatch.GetTimestamp();
        private readonly List<(long Timestamp, long TotalBytes)> _samples = [];
        private long _cumulativeBytes;

        public void RecordAndEnsureSpeed(int bytesRead, FileDownloadSource source)
        {
            var now = Stopwatch.GetTimestamp();
            _cumulativeBytes += bytesRead;
            _samples.Add((now, _cumulativeBytes));

            var elapsedSinceStart = Stopwatch.GetElapsedTime(_startTimestamp, now);
            if (elapsedSinceStart < gracePeriod || _samples.Count < 2) return;

            var pruneCount = 0;
            while (pruneCount < _samples.Count - 1 && Stopwatch.GetElapsedTime(_samples[pruneCount + 1].Timestamp, now) >= window)
            {
                pruneCount++;
            }

            if (pruneCount > 0)
            {
                _samples.RemoveRange(0, pruneCount);
            }

            var oldest = _samples[0];
            var windowElapsed = Stopwatch.GetElapsedTime(oldest.Timestamp, now);
            if (windowElapsed < window) return;

            var windowBytes = _cumulativeBytes - oldest.TotalBytes;
            var bytesPerSecond = windowBytes / windowElapsed.TotalSeconds;
            if (bytesPerSecond < minBytesPerSecond)
            {
                throw new IOException(
                    $"Download speed from {source.Name ?? source.Url} averaged {bytesPerSecond:0} B/s over {windowElapsed.TotalSeconds:0.#}s (minimum {minBytesPerSecond} B/s).");
            }
        }
    }
}
