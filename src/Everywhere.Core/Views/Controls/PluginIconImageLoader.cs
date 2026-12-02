using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Svg.Skia;
using Everywhere.Chat.Links;
using Everywhere.Chat.Plugins;
using LiveMarkdown.Avalonia;
using SkiaSharp;
using Svg;
using SvgImage = Avalonia.Svg.Skia.SvgImage;

namespace Everywhere.Views;

/// <summary>
/// Provides bounded, hardened image loading handlers, decoders, and URI validation
/// for plugin and MCP server icons, alongside global SVG security defaults.
/// </summary>
internal static class PluginIconImageLoader
{
    internal const int MaxDataIconUriLength = 256 * 1024;
    internal const int MaxIconBytes = 1024 * 1024;
    internal const int MaxBitmapDimension = 2048;
    internal const long MaxBitmapPixels = 4_194_304;

    private const int MaxRedirects = 3;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private static readonly string[] AllowedDataImagePrefixes =
    [
        "data:image/svg+xml",
        "data:image/png",
        "data:image/webp",
        "data:image/jpeg",
        "data:image/gif",
        "data:image/x-icon",
        "data:image/vnd.microsoft.icon"
    ];

    private static readonly string[] AllowedHttpImageMediaTypes =
    [
        "image/svg+xml",
        "image/png",
        "image/jpeg",
        "image/webp",
        "image/gif",
        "image/x-icon",
        "image/vnd.microsoft.icon",
        "application/octet-stream"
    ];

    private static readonly SafePluginIconHttpHandler HttpHandler = new();

    internal static IReadOnlyCollection<AsyncImageLoaderHandler> Handlers { get; } =
    [
        HttpHandler,
        BoundedDataUrlHandler.Shared,
        AvaloniaResourceAsyncImageLoaderHandler.Shared
    ];

    internal static IReadOnlyCollection<IImageDecoder> Decoders { get; } =
    [
        BoundedSvgImageDecoder.Shared,
        BoundedBitmapDecoder.Shared
    ];

    /// <summary>
    /// Configures global <see cref="SvgDocument"/> defaults so untrusted SVG payloads
    /// cannot process DTDs or resolve external images and element references.
    /// </summary>
    internal static void ConfigureSvgSecurity()
    {
        SvgDocument.DisableDtdProcessing = true;
        SvgDocument.ResolveExternalImages = ExternalType.None;
        SvgDocument.ResolveExternalElements = ExternalType.None;
    }

    /// <summary>
    /// Configures the proxy used for outbound HTTPS plugin icon fetches.
    /// </summary>
    internal static void ConfigureProxy(IWebProxy proxy)
    {
        HttpHandler.SetProxy(proxy);
    }

    /// <summary>
    /// Validates whether a remote or embedded icon source declared by an MCP server is safe to store and load.
    /// </summary>
    internal static bool IsAllowedRemoteIconSource(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        if (source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return IsAllowedDataImageUri(source);
        }

        return Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            LinkPreviewTransport.IsAllowed(uri);
    }

    /// <summary>
    /// Validates a <c>data:</c> image URI against an explicit MIME prefix allowlist,
    /// delimiter boundary, and encoded character length limit.
    /// </summary>
    internal static bool IsAllowedDataImageUri(string source)
    {
        if (string.IsNullOrWhiteSpace(source) ||
            source.Length > MaxDataIconUriLength ||
            source.IndexOf(',') < 0)
        {
            return false;
        }

        return AllowedDataImagePrefixes.Any(prefix =>
            source.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            source.Length > prefix.Length &&
            source[prefix.Length] is ',' or ';');
    }

    /// <summary>
    /// Synchronously decodes an in-memory <see cref="ChatPluginBeautifulIcon.EncodedImage"/> payload while
    /// enforcing host SVG security defaults and byte/dimension bounds.
    /// </summary>
    internal static bool TryDecodeEncodedImage(
        ReadOnlyMemory<byte> data,
        ChatPluginImageFormat format,
        [NotNullWhen(true)] out IImage? image,
        out IDisposable? ownedResource
    )
    {
        image = null;
        ownedResource = null;

        if (data.IsEmpty || data.Length > MaxIconBytes)
        {
            return false;
        }

        using var stream = MemoryMarshal.TryGetArray(data, out var segment) && segment.Array is not null
            ? new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(data.ToArray(), writable: false);

        switch (format)
        {
            case ChatPluginImageFormat.Svg:
            {
                ConfigureSvgSecurity();
                SvgSource? svgSource = null;
                try
                {
                    svgSource = SvgSource.LoadFromStream(stream);
                    if (svgSource.Picture is null)
                    {
                        svgSource.Dispose();
                        return false;
                    }

                    image = new SvgImage { Source = svgSource };
                    ownedResource = svgSource;
                    return true;
                }
                catch
                {
                    svgSource?.Dispose();
                    return false;
                }
            }
            case ChatPluginImageFormat.Bitmap:
            {
                try
                {
                    if (!IsValidBitmapDimensions(stream))
                    {
                        return false;
                    }

                    stream.Position = 0;
                    var bitmap = new Bitmap(stream);
                    image = bitmap;
                    ownedResource = bitmap;
                    return true;
                }
                catch
                {
                    return false;
                }
            }
            default:
                return false;
        }
    }

    private static bool IsValidBitmapDimensions(Stream stream)
    {
        stream.Position = 0;
        using var managedStream = new SKManagedStream(stream, disposeManagedStream: false);
        using var codec = SKCodec.Create(managedStream);
        if (codec is null)
        {
            return false;
        }

        var info = codec.Info;
        return info is { Width: > 0 and <= MaxBitmapDimension, Height: > 0 and <= MaxBitmapDimension } &&
            (long)info.Width * info.Height <= MaxBitmapPixels;
    }

    private sealed class SafePluginIconHttpHandler : AsyncImageLoaderHandler
    {
        public override IEnumerable<string> SupportedSchemes => ["https"];

        private HttpClient _httpClient = CreateHttpClient(HttpClient.DefaultProxy);

        public void SetProxy(IWebProxy proxy)
        {
            // Swap the shared client atomically without disposing the previous instance mid-flight.
            var nextClient = CreateHttpClient(proxy);
            Volatile.Write(ref _httpClient, nextClient);
        }

        public override async Task<Stream> LoadAsync(Uri uri, CancellationToken cancellationToken)
        {
            await using var response = await LoadBoundedAsync(uri, cachedMetadata: null, cancellationToken).ConfigureAwait(false);
            if (response.Stream is null)
            {
                return Stream.Null;
            }

            var memoryStream = new MemoryStream();
            await response.Stream.CopyToAsync(memoryStream, cancellationToken).ConfigureAwait(false);
            memoryStream.Position = 0;
            return memoryStream;
        }

        public override Task<AsyncImageLoaderResponse> LoadAsync(
            Uri uri,
            AsyncImageLoaderCacheMetadata? cachedMetadata,
            CancellationToken cancellationToken)
        {
            return LoadBoundedAsync(uri, cachedMetadata, cancellationToken);
        }

        private async Task<AsyncImageLoaderResponse> LoadBoundedAsync(
            Uri uri,
            AsyncImageLoaderCacheMetadata? cachedMetadata,
            CancellationToken cancellationToken)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(RequestTimeout);
            var boundedToken = timeoutCts.Token;

            var httpClient = Volatile.Read(ref _httpClient);
            var currentUri = uri;

            for (var hop = 0; ; hop++)
            {
                boundedToken.ThrowIfCancellationRequested();
                if (!IsPublicHttpsUri(currentUri))
                {
                    throw new HttpRequestException("Plugin icon target is not a public HTTPS address.");
                }

                await LinkPreviewTransport.CheckPublicTargetAsync(currentUri, boundedToken).ConfigureAwait(false);

                using var request = CreateRequest(currentUri, hop == 0 ? cachedMetadata : null);
                using var response = await httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, boundedToken)
                    .ConfigureAwait(false);

                if (hop == 0 && response.StatusCode == HttpStatusCode.NotModified)
                {
                    return AsyncImageLoaderResponse.NotModified(CreateMetadata(uri, response, length: null));
                }

                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (hop >= MaxRedirects ||
                        response.Headers.Location is not { } location ||
                        !Uri.TryCreate(currentUri, location, out var nextUri) ||
                        !IsPublicHttpsUri(nextUri))
                    {
                        throw new HttpRequestException("Plugin icon redirect was rejected or exceeded maximum hops.");
                    }

                    currentUri = nextUri;
                    continue;
                }

                response.EnsureSuccessStatusCode();

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrEmpty(mediaType) && !AllowedHttpImageMediaTypes.Contains(mediaType, StringComparer.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Unsupported plugin icon media type: {mediaType}");
                }

                var memoryStream = await ReadBoundedStreamAsync(response.Content, boundedToken).ConfigureAwait(false);
                var metadata = CreateMetadata(uri, response, memoryStream.Length);
                return AsyncImageLoaderResponse.FromStream(memoryStream, metadata);
            }
        }

        private static HttpClient CreateHttpClient(IWebProxy proxy)
        {
            return new HttpClient(LinkPreviewTransport.CreateHandler(proxy))
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }

        private static bool IsPublicHttpsUri(Uri uri) =>
            uri.IsAbsoluteUri &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            LinkPreviewTransport.IsAllowed(uri);

        private static HttpRequestMessage CreateRequest(Uri uri, AsyncImageLoaderCacheMetadata? cachedMetadata)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/svg+xml"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/png"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/webp"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/jpeg"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/gif"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/x-icon", 0.9));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.1));

            if (cachedMetadata is null)
            {
                return request;
            }

            var etag = cachedMetadata.GetHttpETag();
            if (!string.IsNullOrWhiteSpace(etag))
            {
                if (EntityTagHeaderValue.TryParse(etag, out var entityTag))
                {
                    request.Headers.IfNoneMatch.Add(entityTag);
                }
                else
                {
                    request.Headers.TryAddWithoutValidation("If-None-Match", etag);
                }
            }

            if (cachedMetadata.GetHttpLastModified() is { } lastModified)
            {
                request.Headers.IfModifiedSince = lastModified;
            }

            return request;
        }

        private static async Task<MemoryStream> ReadBoundedStreamAsync(HttpContent content, CancellationToken cancellationToken)
        {
            if (content.Headers.ContentLength > MaxIconBytes)
            {
                throw new InvalidDataException("Plugin icon response exceeded maximum allowed byte length.");
            }

            await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var output = new MemoryStream();
            try
            {
                var buffer = new byte[8192];
                while (true)
                {
                    var remainingAllowance = MaxIconBytes - (int)output.Length;
                    var readLength = Math.Min(buffer.Length, remainingAllowance + 1);
                    var bytesRead = await input.ReadAsync(buffer.AsMemory(0, readLength), cancellationToken).ConfigureAwait(false);
                    if (bytesRead == 0)
                    {
                        output.Position = 0;
                        return output;
                    }

                    if (output.Length + bytesRead > MaxIconBytes)
                    {
                        throw new InvalidDataException("Plugin icon stream exceeded maximum allowed byte length.");
                    }

                    output.Write(buffer, 0, bytesRead);
                }
            }
            catch
            {
                await output.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static AsyncImageLoaderCacheMetadata CreateMetadata(Uri uri, HttpResponseMessage response, long? length)
        {
            var now = DateTimeOffset.UtcNow;
            var cacheControl = response.Headers.CacheControl;
            var metadata = AsyncImageLoaderCacheMetadata.Create(uri);

            metadata.CreatedAt = now;
            metadata.StoredAt = now;
            metadata.LastAccessedAt = now;
            metadata.Length = length ?? response.Content.Headers.ContentLength;
            metadata.NoStore = cacheControl?.NoStore == true;
            metadata.NoCache = cacheControl?.NoCache == true;
            metadata.SetHttpCacheControl(cacheControl?.ToString());
            metadata.SetHttpETag(response.Headers.ETag?.ToString());
            metadata.SetHttpLastModified(response.Content.Headers.LastModified);
            metadata.SetContentType(response.Content.Headers.ContentType?.ToString());

            if (cacheControl?.MaxAge is { } maxAge)
            {
                metadata.ExpiresAt = now.Add(maxAge);
            }
            else if (response.Content.Headers.Expires is { } expires)
            {
                metadata.ExpiresAt = expires;
            }

            return metadata;
        }
    }

    private sealed class BoundedDataUrlHandler : AsyncImageLoaderHandler
    {
        public static BoundedDataUrlHandler Shared { get; } = new();

        public override IEnumerable<string> SupportedSchemes => ["data"];

        private BoundedDataUrlHandler() { }

        public override async Task<Stream> LoadAsync(Uri uri, CancellationToken cancellationToken)
        {
            if (!IsAllowedDataImageUri(uri.OriginalString))
            {
                throw new InvalidDataException("Plugin data icon URI failed safety validation.");
            }

            var stream = await DataUrlAsyncImageLoaderHandler.Shared.LoadAsync(uri, cancellationToken).ConfigureAwait(false);
            if (stream is not { CanSeek: true, Length: > MaxIconBytes })
            {
                return stream;
            }

            await stream.DisposeAsync().ConfigureAwait(false);
            throw new InvalidDataException("Plugin data icon payload exceeded maximum allowed byte length.");
        }
    }

    private sealed class BoundedSvgImageDecoder : IImageDecoder
    {
        public static BoundedSvgImageDecoder Shared { get; } = new();

        private BoundedSvgImageDecoder() { }

        public Task<IImage?> TryDecodeAsync(Image target, Stream stream, Uri uri, CancellationToken cancellationToken)
        {
            if (stream is { CanSeek: true, Length: > MaxIconBytes })
            {
                return Task.FromResult<IImage?>(null);
            }

            return SvgImageDecoder.Shared.TryDecodeAsync(target, stream, uri, cancellationToken);
        }
    }

    private sealed class BoundedBitmapDecoder : IImageDecoder
    {
        public static BoundedBitmapDecoder Shared { get; } = new();

        private BoundedBitmapDecoder() { }

        public Task<IImage?> TryDecodeAsync(Image target, Stream stream, Uri uri, CancellationToken cancellationToken)
        {
            if (stream is { CanSeek: true, Length: > MaxIconBytes })
            {
                return Task.FromResult<IImage?>(null);
            }

            try
            {
                if (!IsValidBitmapDimensions(stream))
                {
                    return Task.FromResult<IImage?>(null);
                }

                stream.Position = 0;
                return DefaultBitmapDecoder.Shared.TryDecodeAsync(target, stream, uri, cancellationToken);
            }
            catch
            {
                return Task.FromResult<IImage?>(null);
            }
        }
    }
}
