using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Everywhere.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace Everywhere.Core.Tests.Common;

public class FileDownloadServiceTests
{
    [Test]
    public async Task DownloadAsync_FallsBackToResponsiveSource()
    {
        var bytes = "hello runtime"u8.ToArray();
        using var temp = new TempFile();
        var service = CreateService(request =>
        {
            if (request.RequestUri!.Host == "bad.test")
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes)
            };
        });

        var result = await service.DownloadAsync(
            new FileDownloadRequest(
                temp.Path,
                [
                    new FileDownloadSource("https://bad.test/runtime.zip"),
                    new FileDownloadSource("https://good.test/runtime.zip")
                ],
                bytes.Length,
                Sha256(bytes)));

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(temp.Path));
            Assert.That(File.ReadAllBytes(temp.Path), Is.EqualTo(bytes));
        });
    }

    [Test]
    public async Task DownloadAsync_ResumesPartialDownload()
    {
        var bytes = "partial runtime"u8.ToArray();
        using var temp = new TempFile();
        await File.WriteAllBytesAsync(temp.Path + ".part", bytes[..7]);
        var sawRange = false;

        var service = CreateService(request =>
        {
            sawRange = request.Headers.Range?.Ranges.Single().From == 7;
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(bytes[7..])
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(7, bytes.Length - 1, bytes.Length);
            return response;
        });

        await service.DownloadAsync(
            new FileDownloadRequest(
                temp.Path,
                [new FileDownloadSource("https://good.test/runtime.zip")],
                bytes.Length,
                Sha256(bytes)));

        Assert.Multiple(() =>
        {
            Assert.That(sawRange, Is.True);
            Assert.That(File.ReadAllBytes(temp.Path), Is.EqualTo(bytes));
        });
    }

    [Test]
    public async Task DownloadAsync_RestartsWhenRangeIsIgnored()
    {
        var bytes = "restart runtime"u8.ToArray();
        using var temp = new TempFile();
        await File.WriteAllBytesAsync(temp.Path + ".part", bytes[..4]);
        var ignoredRange = false;

        var service = CreateService(request =>
        {
            if (request.Headers.Range is not null)
            {
                ignoredRange = true;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes)
            };
        });

        await service.DownloadAsync(
            new FileDownloadRequest(
                temp.Path,
                [new FileDownloadSource("https://good.test/runtime.zip")],
                bytes.Length,
                Sha256(bytes)));

        Assert.Multiple(() =>
        {
            Assert.That(ignoredRange, Is.True);
            Assert.That(File.ReadAllBytes(temp.Path), Is.EqualTo(bytes));
        });
    }

    [Test]
    public async Task DownloadAsync_ReportsIndeterminateProgressWhenSizeIsUnknown()
    {
        var bytes = "unknown length runtime"u8.ToArray();
        using var temp = new TempFile();
        var progress = new RecordingProgress();
        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnknownLengthContent(bytes)
        });

        await service.DownloadAsync(
            new FileDownloadRequest(
                temp.Path,
                [new FileDownloadSource("https://good.test/runtime.zip")],
                Sha256Digest: Sha256(bytes)),
            progress);

        Assert.Multiple(() =>
        {
            Assert.That(progress.Values.Any(double.IsNaN), Is.True);
            Assert.That(progress.Values[^1], Is.EqualTo(1d));
            Assert.That(File.ReadAllBytes(temp.Path), Is.EqualTo(bytes));
        });
    }

    [Test]
    public async Task DownloadAsync_PrioritizesLowerPriorityNumberOverFasterMirrorInHigherNumberTier()
    {
        var bytes = "priority tier test payload"u8.ToArray();
        using var temp = new TempFile();
        var requestedHosts = new List<string>();
        var gate = new object();

        var service = CreateService(
            async (request, ct) =>
            {
                var host = request.RequestUri!.Host;
                if (host == "primary.test")
                {
                    await Task.Delay(40, ct).ConfigureAwait(false);
                }

                if (request.Headers.Range is null)
                {
                    lock (gate) requestedHosts.Add(host);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                };
            },
            CreateFastTuning());

        await service.DownloadAsync(
            new FileDownloadRequest(
                temp.Path,
                [
                    new FileDownloadSource("https://backup.test/file.bin", Priority: 1),
                    new FileDownloadSource("https://primary.test/file.bin", Priority: 0)
                ],
                bytes.Length,
                Sha256(bytes)));

        Assert.Multiple(() =>
        {
            Assert.That(requestedHosts, Is.EqualTo(new[] { "primary.test" }));
            Assert.That(File.ReadAllBytes(temp.Path), Is.EqualTo(bytes));
        });
    }

    [Test]
    public async Task DownloadAsync_RacesSamePriorityTierAndPrefersHigherThroughput()
    {
        var bytes = new byte[96 * 1024];
        Random.Shared.NextBytes(bytes);
        using var temp = new TempFile();
        var downloadHosts = new List<string>();
        var gate = new object();

        var service = CreateService(
            async (request, ct) =>
            {
                var host = request.RequestUri!.Host;
                if (host == "slow.test")
                {
                    await Task.Delay(80, ct).ConfigureAwait(false);
                }

                var range = request.Headers.Range?.Ranges.SingleOrDefault();
                if (range is { From: 0, To: { } to })
                {
                    var sampleLen = (int)Math.Min(bytes.Length, to + 1);
                    return new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(bytes[..sampleLen])
                    };
                }

                lock (gate) downloadHosts.Add(host);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                };
            },
            CreateFastTuning());

        await service.DownloadAsync(
            new FileDownloadRequest(
                temp.Path,
                [
                    new FileDownloadSource("https://slow.test/file.bin", Priority: 0),
                    new FileDownloadSource("https://fast.test/file.bin", Priority: 0)
                ],
                bytes.Length,
                Sha256(bytes)));

        Assert.Multiple(() =>
        {
            Assert.That(downloadHosts, Is.EqualTo(new[] { "fast.test" }));
            Assert.That(File.ReadAllBytes(temp.Path), Is.EqualTo(bytes));
        });
    }

    [Test]
    public async Task DownloadAsync_PreservesDuplicateUrlsAndRetriesWhenFirstAttemptFails()
    {
        var bytes = "duplicate mirror retry"u8.ToArray();
        using var temp = new TempFile();
        var downloadAttempts = 0;

        var service = CreateService(
            (request, _) =>
            {
                if (request.Headers.Range is not null)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                }

                var attempt = Interlocked.Increment(ref downloadAttempts);
                if (attempt == 1)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                });
            },
            CreateFastTuning());

        await service.DownloadAsync(
            new FileDownloadRequest(
                temp.Path,
                [
                    new FileDownloadSource("https://mirror.test/file.bin"),
                    new FileDownloadSource("https://mirror.test/file.bin")
                ],
                bytes.Length,
                Sha256(bytes)));

        Assert.Multiple(() =>
        {
            Assert.That(downloadAttempts, Is.EqualTo(2));
            Assert.That(File.ReadAllBytes(temp.Path), Is.EqualTo(bytes));
        });
    }

    [Test]
    public async Task DownloadAsync_ResetsTempFileWhenServerReturns416()
    {
        var bytes = "range not satisfiable reset"u8.ToArray();
        using var temp = new TempFile();
        await File.WriteAllBytesAsync(temp.Path + ".part", [1, 2, 3, 4, 5]);
        var saw416 = false;

        var service = CreateService(
            (request, _) =>
            {
                if (request.Headers.Range is not null)
                {
                    saw416 = true;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                });
            });

        await service.DownloadAsync(
            new FileDownloadRequest(
                temp.Path,
                [new FileDownloadSource("https://good.test/runtime.zip")],
                bytes.Length,
                Sha256(bytes)));

        Assert.Multiple(() =>
        {
            Assert.That(saw416, Is.True);
            Assert.That(File.ReadAllBytes(temp.Path), Is.EqualTo(bytes));
        });
    }

    [Test]
    public async Task DownloadAsync_AbortsStalledStreamAndFallsBack()
    {
        var bytes = "stalled fallback recovery"u8.ToArray();
        using var temp = new TempFile();
        var fallbackUsed = false;

        var service = CreateService(
            (request, _) =>
            {
                if (request.RequestUri!.Host == "stall.test")
                {
                    if (request.Headers.Range is not null)
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
                        {
                            Content = new ByteArrayContent([1, 2, 3, 4])
                        });
                    }

                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new StallingReadStream([1, 2, 3], hangAfterFirstRead: true))
                    });
                }

                if (request.Headers.Range is null)
                {
                    fallbackUsed = true;
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                });
            },
            CreateFastTuning());

        await service.DownloadAsync(
            new FileDownloadRequest(
                temp.Path,
                [
                    new FileDownloadSource("https://stall.test/file.bin"),
                    new FileDownloadSource("https://healthy.test/file.bin")
                ],
                bytes.Length,
                Sha256(bytes),
                StallTimeout: TimeSpan.FromMilliseconds(80)));

        Assert.Multiple(() =>
        {
            Assert.That(fallbackUsed, Is.True);
            Assert.That(File.ReadAllBytes(temp.Path), Is.EqualTo(bytes));
        });
    }

    [Test]
    public async Task DownloadAsync_AbortsSustainedLowSpeedOnlyWhenFallbackExists()
    {
        var bytes = new byte[12];
        Random.Shared.NextBytes(bytes);
        using var tempWithFallback = new TempFile();
        using var tempSingle = new TempFile();
        var usedFallback = false;

        var service = CreateService(
            (request, _) =>
            {
                if (request.RequestUri!.Host == "trickle.test")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new TrickleStream(bytes, chunkSize: 1, delayPerChunkMs: 20))
                    });
                }

                usedFallback = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                });
            },
            CreateFastTuning());

        await service.DownloadAsync(
            new FileDownloadRequest(
                tempWithFallback.Path,
                [
                    new FileDownloadSource("https://trickle.test/file.bin", Priority: 0),
                    new FileDownloadSource("https://fast.test/file.bin", Priority: 1)
                ],
                bytes.Length,
                Sha512Digest: Sha512(bytes),
                MinBytesPerSecond: 100_000,
                LowSpeedGracePeriod: TimeSpan.FromMilliseconds(20),
                LowSpeedWindow: TimeSpan.FromMilliseconds(60)));

        await service.DownloadAsync(
            new FileDownloadRequest(
                tempSingle.Path,
                [new FileDownloadSource("https://trickle.test/file.bin")],
                bytes.Length,
                Sha512Digest: "sha512:" + Sha512(bytes),
                MinBytesPerSecond: 100_000,
                LowSpeedGracePeriod: TimeSpan.FromMilliseconds(20),
                LowSpeedWindow: TimeSpan.FromMilliseconds(60)));

        Assert.Multiple(() =>
        {
            Assert.That(usedFallback, Is.True);
            Assert.That(File.ReadAllBytes(tempWithFallback.Path), Is.EqualTo(bytes));
            Assert.That(File.ReadAllBytes(tempSingle.Path), Is.EqualTo(bytes));
        });
    }

    private static FileDownloadService CreateService(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
        CreateService((request, _) => Task.FromResult(handler(request)));

    private static FileDownloadService CreateService(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler,
        FileDownloadTuningOptions? tuning = null)
    {
        var messageHandler = new DelegateHandler(handler);
        return new FileDownloadService(
            new StaticHttpClientFactory(() => new HttpClient(messageHandler, disposeHandler: false)),
            NullLogger<FileDownloadService>.Instance,
            tuning ?? FileDownloadTuningOptions.Default);
    }

    private static FileDownloadTuningOptions CreateFastTuning() => new(
        ProbeTimeout: TimeSpan.FromMilliseconds(500),
        ProbeGracePeriod: TimeSpan.FromMilliseconds(40),
        ProbeSampleBytes: 64 * 1024,
        StallTimeout: TimeSpan.FromSeconds(5),
        MinBytesPerSecond: 32 * 1024,
        LowSpeedGracePeriod: TimeSpan.FromMilliseconds(50),
        LowSpeedWindow: TimeSpan.FromMilliseconds(100));

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string Sha512(byte[] bytes) => Convert.ToHexString(SHA512.HashData(bytes));

    private sealed class StaticHttpClientFactory(Func<HttpClient> createClient) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => createClient();
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler
    ) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class StallingReadStream(byte[] initialBytes, bool hangAfterFirstRead) : Stream
    {
        private bool _hasReadInitial;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_hasReadInitial)
            {
                _hasReadInitial = true;
                var toCopy = Math.Min(buffer.Length, initialBytes.Length);
                initialBytes.AsSpan(0, toCopy).CopyTo(buffer.Span);
                return toCopy;
            }

            if (hangAfterFirstRead)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }

            return 0;
        }
    }

    private sealed class TrickleStream(byte[] data, int chunkSize, int delayPerChunkMs) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset >= data.Length) return 0;

            await Task.Delay(delayPerChunkMs, cancellationToken).ConfigureAwait(false);
            var count = Math.Min(chunkSize, Math.Min(buffer.Length, data.Length - _offset));
            data.AsSpan(_offset, count).CopyTo(buffer.Span);
            _offset += count;
            return count;
        }
    }

    private sealed class RecordingProgress : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value) => Values.Add(value);
    }

    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return stream.WriteAsync(bytes).AsTask();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class TempFile : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.CreateVersion7() + ".bin");

        public void Dispose()
        {
            File.Delete(Path);
            File.Delete(Path + ".part");
        }
    }
}
