using System.ComponentModel;
using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Media;
using Everywhere.Chat.Permissions;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Prompting.Documents;
using Everywhere.Views;
using Everywhere.Web;
using KubaiIcons.Avalonia;
using Tabler.Avalonia;
using Microsoft.Extensions.Logging;
using Everywhere.Harness;

namespace Everywhere.Chat.Plugins.BuiltIn;

public sealed class WebPlugin : BuiltInChatPlugin
{
    /// <inheritdoc />
    public override IDynamicLocaleKey HeaderKey { get; } = new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Web_Header);

    /// <inheritdoc />
    public override IDynamicLocaleKey DescriptionKey { get; } = new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Web_Description);

    /// <inheritdoc />
    public override TablerIconKind? Icon => TablerIconKind.World;

    /// <inheritdoc />
    public override ChatPluginBeautifulIcon? BeautifulIcon { get; } =
        new ChatPluginBeautifulIcon.KubaiLayered(KubaiLayeredIconKind.Globe, Color.FromRgb(0x3B, 0x82, 0xF6));

    /// <inheritdoc />
    public override IReadOnlyList<SettingsItem> SettingsItems => [.. _webSearchEngineSelection.SettingsItems, .. _webBrowserSettings.SettingsItems];

    /// <inheritdoc />
    public override bool HasQuickSettings => true;

    private readonly WebSearchEngineSettings _webSearchEngineSettings;
    private readonly WebSearchEngineSelection _webSearchEngineSelection;
    private readonly IWebSearchEngineRegistry _webSearchEngineRegistry;
    private readonly WebBrowserSettings _webBrowserSettings;
    private readonly IWebBrowserHost _webBrowserHost;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<WebPlugin> _logger;

    public WebPlugin(
        Settings settings,
        IWebSearchEngineRegistry webSearchEngineRegistry,
        IWebBrowserHost webBrowserHost,
        IHttpClientFactory httpClientFactory,
        ILogger<WebPlugin> logger
    ) : base("web")
    {
        _webSearchEngineSettings = settings.Plugin.WebSearchEngine;
        _webSearchEngineRegistry = webSearchEngineRegistry;
        _webSearchEngineSelection = new WebSearchEngineSelection(_webSearchEngineSettings, _webSearchEngineRegistry);
        _webBrowserSettings = settings.Plugin.WebBrowser;
        _webBrowserHost = webBrowserHost;
        _httpClientFactory = httpClientFactory;
        _logger = logger;

        _functionsSource.Edit(list =>
        {
            list.Add(
                new NativeChatFunction(
                    SearchAsync,
                    ChatFunctionPermissions.NetworkAccess,
                    icon: TablerIconKind.WorldSearch,
                    supportsParallelInvoke: true,
                    permissionConsentHook: BypassPermissionConsentHook));
            list.Add(
                new NativeChatFunction(
                    ExtractAsync,
                    ChatFunctionPermissions.NetworkAccess,
                    icon: TablerIconKind.WorldDownload,
                    outputSpillOptions: ToolOutputSpillOptions.Markdown));
        });
    }

    /// <inheritdoc />
    public override Control CreateQuickSettingsControl() => new WebSearchEngineQuickSettingsControl(_webSearchEngineSelection);

    /// <inheritdoc />
    public override void Dispose()
    {
        _webSearchEngineSelection.Dispose();
        base.Dispose();
    }

    private IWebSearchEngineConnector CreateConnector()
    {
        return _webSearchEngineRegistry.TryCreateConnector(_webSearchEngineSettings.SelectedProviderId, _httpClientFactory) ??
            throw new HandledException(
                new ArgumentException(
                    "No web-search provider is configured. Ask the user to select one in Settings > Web Search."),
                LocaleKey.BuiltInChatPlugin_Web_NoWebSearchEngineProviderSelected_ErrorMessage);
    }

    /// <summary>
    /// Performs a web search using the provided query, count, and offset.
    /// </summary>
    /// <param name="displaySink"></param>
    /// <param name="query">The text to search for.</param>
    /// <param name="count">The number of results to return. Default is 10.</param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous operation. The value of the TResult parameter contains the search results as a string.</returns>
    /// <remarks>
    /// This method is marked as "unsafe." The usage of JavaScriptEncoder.UnsafeRelaxedJsonEscaping may introduce security risks.
    /// Only use this method if you are aware of the potential risks and have validated the input to prevent security vulnerabilities.
    /// </remarks>
    [ChatFunction("web_search")]
    [Description(
        "Searches the public web for real-time information. Returns a JSON array of web pages. " +
        "STRICTLY confined to internet content; DO NOT use to search local files or personal data. " +
        "Results may be inaccurate.")]
    [DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Web_WebSearch_Header, LocaleKey.BuiltInChatPlugin_Web_WebSearch_Description)]
    private async Task<PromptNode> SearchAsync(
        [FromChatServices] IChatPluginDisplaySink displaySink,
        [Description("Search query")] string query,
        [Description("Number of results. Default is 10.")] int count = 10,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("Performing web search with query: {Query}, count: {Count}", query, count);
        using var connector = CreateConnector();

        await displaySink.AppendDynamicLocaleKeyAsync(
            new FormattedDynamicLocaleKey(
                LocaleKey.BuiltInChatPlugin_Web_WebSearch_Searching,
                new DirectLocaleKey(query)));

        var results = (await connector.SearchAsync(query, count, cancellationToken).ConfigureAwait(false)).AsValueEnumerable().ToArray();

        await displaySink.AppendUrlsAsync(
            results
                .AsValueEnumerable()
                .Select(r => new ChatPluginUrl(r.Link, new DirectLocaleKey((r.Name ?? r.Value).SafeSubstring(0, 64))))
                .ToArray());

        var document = new PromptDocument();
        foreach (var r in results)
        {
            document.Add(
                new PromptElement("result")
                    .AttributeNotNullOrEmpty("name", r.Name)
                    .AttributeNotNullOrEmpty("url", r.Link)
                    .ChildNotNullOrEmpty(r.Value));
        }

        return document;
    }

    [ChatFunction("web_extract")]
    [Description("Fetch and extract the main content from a web page. This tool is useful for summarizing or analyzing the content of a webpage.")]
    [DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Web_WebExtract_Header, LocaleKey.BuiltInChatPlugin_Web_WebExtract_Description)]
    private async Task<string> ExtractAsync(
        [FromChatServices] IChatPluginUserInterface userInterface,
        [Description("An array of URLs to fetch content from. Maximum 10.")] IReadOnlyList<string> urls,
        CancellationToken cancellationToken = default
    )
    {
        var displaySink = userInterface.DisplaySink;

        switch (urls.Count)
        {
            case 0:
            {
                throw new HandledFunctionInvokingException(
                    HandledFunctionInvokingExceptionType.ArgumentError,
                    nameof(urls),
                    new ArgumentException("At least one URL must be provided."));
            }
            case > 10:
            {
                throw new HandledFunctionInvokingException(
                    HandledFunctionInvokingExceptionType.ArgumentError,
                    nameof(urls),
                    new ArgumentException("A maximum of 10 URLs can be processed at once."));
            }
        }

        // Uri equality normalizes the scheme and host without incorrectly treating the path as
        // case-insensitive. Some HTTP servers distinguish /Page from /page, so a string comparer
        // would be too aggressive here.
        var validatedUrls = urls
            .AsValueEnumerable()
            .Select(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
                ? uri
                : throw new HandledFunctionInvokingException(
                    HandledFunctionInvokingExceptionType.ArgumentError,
                    nameof(urls),
                    new ArgumentException($"Invalid URL format: {url}. Only absolute http/https URLs are allowed.")))
            .Distinct()
            .ToArray();

        // The invocation preview contains only validated URIs; the view derives their host labels.
        await userInterface.SetActivityPreviewAsync(new ChatPluginUrlsActivityPreview(validatedUrls));

        // Keep one compact durable URL block for the explicitly expanded history view. This
        // replaces the previous per-worker "visiting" text blocks, which were transient status
        // messages but were unnecessarily serialized as detailed output.
        await displaySink.AppendUrlsAsync(
            validatedUrls
                .AsValueEnumerable()
                .Select(uri => new ChatPluginUrl(uri.AbsoluteUri, new DirectLocaleKey(uri.Host)))
                .ToArray());

        var extractions = await Task.WhenAll(
            validatedUrls.Select(async uri =>
            {
                var absoluteUri = uri.AbsoluteUri;
                try
                {
                    var extraction = await _webBrowserHost.ExtractPageAsync(absoluteUri, cancellationToken);
                    return (absoluteUri, extraction, error: null);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // A cancellation requested by ChatService belongs to the whole tool
                    // invocation, not to one URL. Let it escape this per-URL task so Task.WhenAll
                    // propagates cancellation instead of turning an aborted request into a normal
                    // extraction error that would be sent back to the model.
                    throw;
                }
                catch (Exception ex)
                {
                    ex = HandledFunctionInvokingException.Handle(ex);
                    _logger.LogError(ex, "Failed to extract content from URL: {Url}", absoluteUri);
                    return (absoluteUri, extraction: default(WebPageExtractionResult), error: (string?)ex.Message);
                }
            }));

        var resultBuilder = new StringBuilder();
        foreach (var (url, extraction, error) in extractions)
        {
            resultBuilder.Append("# Content from ").AppendLine(url).AppendLine();

            if (error != null)
            {
                resultBuilder.AppendLine("# Failed to extract:").AppendLine(error);
            }
            else if (extraction is { Markdown: { } markdown })
            {
                var confidence = extraction.Selection?.Confidence ?? (extraction.ContentLength > 0 ? 1 : 0);
                resultBuilder
                    .Append("Extraction: selected=")
                    .Append(WebExtractionUtilities.FormatSource(extraction.Source))
                    .Append(", confidence=")
                    .Append(confidence.ToString("0.00", CultureInfo.InvariantCulture))
                    .Append(", length=")
                    .Append(extraction.ContentLength.ToString(CultureInfo.InvariantCulture))
                    .AppendLine();

                if (extraction.Selection is { Scores.Count: > 0 } selection)
                {
                    resultBuilder.Append("Candidates: ");
                    for (var j = 0; j < selection.Scores.Count; j++)
                    {
                        if (j > 0) resultBuilder.Append(", ");

                        var score = selection.Scores[j];
                        resultBuilder
                            .Append(WebExtractionUtilities.FormatSource(score.Source))
                            .Append('=')
                            .Append(score.Score.ToString("0.00", CultureInfo.InvariantCulture))
                            .Append('/')
                            .Append(score.ContentLength.ToString(CultureInfo.InvariantCulture));
                    }

                    resultBuilder.AppendLine();
                }

                resultBuilder.AppendLine();
                resultBuilder.Append(markdown);
            }

            resultBuilder.AppendLine().AppendLine("------").AppendLine();
        }

        return resultBuilder.ToString();
    }
}
