using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem.Patching;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Prompting;
using Everywhere.Prompting.Documents;
using KubaiIcons.Avalonia;
using Tabler.Avalonia;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Everywhere.Harness;

namespace Everywhere.Chat.Plugins.BuiltIn;

/// <summary>
/// Provides model-facing file operations while delegating resource semantics to file handlers.
/// </summary>
public sealed partial class FileSystemPlugin : BuiltInChatPlugin
{
    // The renderer reserves this much for the continuation before including any file content.
    internal const int ContinuationTokenReserve = 64;

    private static TimeSpan RegexTimeout => TimeSpan.FromSeconds(3);

    /// <inheritdoc />
    public override IDynamicLocaleKey HeaderKey { get; } = new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_FileSystem_Header);

    /// <inheritdoc />
    public override IDynamicLocaleKey DescriptionKey { get; } = new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_FileSystem_Description);

    /// <inheritdoc />
    public override TablerIconKind? Icon => TablerIconKind.Folders;

    /// <inheritdoc />
    public override ChatPluginBeautifulIcon? BeautifulIcon { get; } =
        new ChatPluginBeautifulIcon.KubaiLayered(KubaiLayeredIconKind.Folders, Color.FromRgb(0xF5, 0x9E, 0x0B));

    /// <inheritdoc />
    public override IReadOnlyList<SettingsItem> PermissionSettingsItems => _fileSystemSettings.SettingsItems;

    private readonly FileSystemSettings _fileSystemSettings;
    private readonly FileHandlerContextFactory _contextFactory;
    private readonly ILogger<FileSystemPlugin> _logger;

    public FileSystemPlugin(Settings settings, FileHandlerContextFactory contextFactory, ILogger<FileSystemPlugin> logger) : base("file_system")
    {
        _fileSystemSettings = settings.Plugin.FileSystem;
        _contextFactory = contextFactory;
        _logger = logger;

        _functionsSource.Edit(list =>
        {
            list.Add(
                new NativeChatFunction(
                    SearchFilesAsync,
                    ChatFunctionPermissions.FileRead,
                    TablerIconKind.FolderSearch,
                    supportsBackgrounding: true,
                    beforeCallHook: CreateFilePreview));
            list.Add(
                new NativeChatFunction(
                    SearchFileContentAsync,
                    ChatFunctionPermissions.FileRead,
                    TablerIconKind.FileSearch,
                    supportsBackgrounding: true,
                    beforeCallHook: CreateFilePreview));
            list.Add(
                new NativeChatFunction(
                    ReadFileAsync,
                    ChatFunctionPermissions.FileRead,
                    TablerIconKind.FileSpark,
                    outputSpillOptions: ToolOutputSpillOptions.Unlimited,
                    supportsBackgrounding: true,
                    beforeCallHook: CreateFilePreview));
            list.Add(
                new NativeChatFunction(
                    ApplyPatchAsync,
                    ChatFunctionPermissions.FileAccess,
                    TablerIconKind.FilePencil,
                    supportsBackgrounding: true,
                    permissionConsentHook: BypassPermissionConsentHook));
        });
    }

    // parts of algorithms for file searching are inspired by VS Code's implementation:
    // https://github.com/microsoft/vscode/tree/dc1de9b2cf2defca5e4fcfa120a7cf348e57b55b/extensions/copilot/src/extension/tools/node/findFilesTool.tsx
    [ChatFunction("search_files")]
    [Description("Search for files and directories in a path matching a regex. Common build and hidden folders are ignored.")]
    [DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_FileSystem_SearchFiles_Header, LocaleKey.BuiltInChatPlugin_FileSystem_SearchFiles_Description)]
    private async Task<string> SearchFilesAsync(
        [FromChatServices] IChatPluginUserInterface userInterface,
        [FromChatServices] ChatContext chatContext,
        string path,
        [Description("Regex search pattern to match file and directory names")] string filePattern = ".*",
        int skip = 0,
        [Description("Maximum number of results to return. Max is 1000")] int maxCount = 100,
        CancellationToken cancellationToken = default
    )
    {
        skip = Math.Max(0, skip);
        maxCount = Math.Clamp(maxCount, 0, 1000);

        LogSearchingFilesInPath(path, filePattern, skip, maxCount);

        var context = await _contextFactory.CreateAsync(path, chatContext.WorkingDirectory, cancellationToken);
        await PublishFileReferenceAsync(
            userInterface,
            new ChatPluginFileReference(context.Path) { IsDirectory = context.IsDirectory },
            filePattern is ".*" ? null : new DirectLocaleKey(filePattern));

        var regex = CreateRegex(filePattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        var fileReferences = new List<ChatPluginFileReference>();
        var results = new List<string>();
        var totalResults = 0;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(20));

        try
        {
            await foreach (var (itemPath, isDirectory) in context.Handler.EnumerateAsync(context, regex, true, true, cts.Token))
            {
                totalResults++;
                if (totalResults <= skip || results.Count >= maxCount) continue;

                results.Add(itemPath);
                fileReferences.Add(new ChatPluginFileReference(itemPath) { IsDirectory = isDirectory });
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (results.Count == 0)
            {
                return "Search timed out after 20 seconds. No files found.";
            }
        }

        if (results.Count == 0)
        {
            return "No files found.";
        }

        await userInterface.DisplaySink.AppendFileReferencesAsync(fileReferences);

        var output = new StringBuilder();
        output.AppendLine($"{totalResults} total {(totalResults == 1 ? "result" : "results")}");
        foreach (var result in results)
        {
            output.AppendLine(result);
        }

        if (totalResults > skip + results.Count)
        {
            output.AppendLine($"... {totalResults - skip - results.Count} more result(s) omitted due to maxCount");
        }

        return output.TrimEnd('\r', '\n').ToString();
    }

    [ChatFunction("search_file_content")]
    [Description("Search text in one file or all matching files below a directory. Supports regex and literal patterns.")]
    [DynamicLocaleKey(
        LocaleKey.BuiltInChatPlugin_FileSystem_SearchFileContent_Header,
        LocaleKey.BuiltInChatPlugin_FileSystem_SearchFileContent_Description)]
    private async Task<string> SearchFileContentAsync(
        [FromChatServices] IChatPluginUserInterface userInterface,
        [FromChatServices] ChatContext chatContext,
        [Description("File or directory path to search")] string path,
        [Description("Text or regex pattern to search for within the file")] string pattern,
        [Description("Whether the pattern is a regular expression")] bool isRegex = true,
        bool ignoreCase = true,
        [Description("Regex pattern to include files to search")] string filePattern = ".*",
        [Description("Maximum number of matching lines to return. Max is 200")] int maxResults = 20,
        CancellationToken cancellationToken = default
    )
    {
        LogSearchingFileContentInPath(path, pattern, isRegex, ignoreCase, filePattern);

        var options = RegexOptions.Compiled | RegexOptions.Multiline;
        if (ignoreCase) options |= RegexOptions.IgnoreCase;
        var searchRegex = CreateRegex(isRegex ? pattern : Regex.Escape(pattern), options);
        var fileRegex = CreateRegex(filePattern, RegexOptions.Compiled | RegexOptions.IgnoreCase);
        var root = await _contextFactory.CreateAsync(path, chatContext.WorkingDirectory, cancellationToken);
        var rootReference = new ChatPluginFileReference(root.Path) { IsDirectory = root.IsDirectory };
        await userInterface.SetActivityPreviewAsync(new ChatPluginFileReferencesActivityPreview([rootReference], new DirectLocaleKey(pattern)));
        if (root.IsDirectory)
        {
            await userInterface.DisplaySink.AppendFileReferencesAsync(rootReference);
        }

        maxResults = Math.Clamp(maxResults, 1, 200);
        var internalMaxResults = maxResults * 5;
        var matches = new List<FileContentMatch>();
        var limitHit = false;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(20));

        try
        {
            await foreach (var (itemPath, _) in root.Handler.EnumerateAsync(root, fileRegex, true, true, cts.Token))
            {
                if (matches.Count >= internalMaxResults)
                {
                    limitHit = true;
                    break;
                }

                var context = await _contextFactory.CreateAsync(itemPath, root.WorkingDirectory, cts.Token);
                try
                {
                    var result = await context.Handler.SearchContentAsync(context, searchRegex, cts.Token);
                    var remaining = internalMaxResults - matches.Count;
                    limitHit |= result.LimitHit || result.Matches.Count > remaining;
                    matches.AddRange(result.Matches.Take(remaining));
                }
                catch (HandledException ex) when (ex.InnerException is NotSupportedException)
                {
                    // Binary files and directories are deliberately skipped during a recursive search.
                }
                catch (HandledException ex) when (ex.InnerException is InvalidOperationException && context.FileSystemInfo is DirectoryInfo)
                {
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (matches.Count == 0)
            {
                if (!root.IsDirectory)
                {
                    await userInterface.DisplaySink.AppendFileReferencesAsync(rootReference);
                }

                return "Search timed out after 20 seconds. Found 0 files with matches so far. Try a more specific search pattern or path.";
            }

            limitHit = true;
        }

        if (matches.Count == 0)
        {
            if (!root.IsDirectory)
            {
                await userInterface.DisplaySink.AppendFileReferencesAsync(rootReference);
            }

            return $"No matching lines found for {(isRegex ? "regex" : "literal text")} '{pattern}'.";
        }

        return await BuildSearchOutputAsync(userInterface.DisplaySink, matches, pattern, maxResults, limitHit);
    }

    [ChatFunction("read_file")]
    [Description(
        """
        Read a local path or file:// URI in bounded chunks.
        Text files use 1-based logical line offsets; PDFs use text extraction and global logical line offsets with page metadata; binary files use 1-based byte offsets and return hexadecimal data.
        docx, xlsx, pptx are not supported. Use `officecli` instead.
        To see an image, use `view_image` when available.
        """)]
    [DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_FileSystem_ReadFile_Header, LocaleKey.BuiltInChatPlugin_FileSystem_ReadFile_Description)]
    private async Task<PromptNode> ReadFileAsync(
        [FromChatServices] IChatPluginUserInterface userInterface,
        [FromChatServices] ChatContext chatContext,
        [Description(
            """
            Path or URI of the file.
            A relative local path resolves against the current working directory; absolute paths and file:// URIs are supported.
            Other URI schemes are unsupported.
            """)]
        string path,
        [Description("1-based line or byte offset. To continue, use the returned offset and column (if given).")]
        int offset = 1,
        [Description("Maximum number of logical lines or bytes to return.")] int limit = 2000,
        [Description("1-based UTF-16 column within the first text or PDF line. Use only to resume a split line.")] int column = 1,
        CancellationToken cancellationToken = default
    )
    {
        LogReadingFileAtPath(path, offset, limit);

        var context = await _contextFactory.CreateAsync(path, chatContext.WorkingDirectory, cancellationToken);
        await PublishFileReferenceAsync(userInterface, new ChatPluginFileReference(context.Path) { IsDirectory = context.IsDirectory });
        var invocation = FunctionCallContext.Current;
        var maxTokens = invocation?.InlineTokenBudget ?? ToolOutputWriter.DefaultMaxInlineTokens;
        var page = await ReadContentAsync(context, offset, limit, column, maxTokens, cancellationToken);
        invocation?.RenderPage = page.RenderPage;
        return page.Content;
    }

    /// <summary>
    /// Reads a review resource through the normal handlers without chat presentation.
    /// </summary>
    public async Task<PromptNode> ReadForApprovalAsync(
        string path,
        string workingDirectory,
        int offset,
        int limit,
        CancellationToken cancellationToken,
        int column = 1
    )
    {
        var page = await ReadApprovalPageAsync(
            path,
            workingDirectory,
            offset,
            limit,
            column,
            ToolOutputWriter.DefaultMaxInlineTokens,
            cancellationToken);
        return page.Content;
    }

    internal async Task<FileReadPage> ReadApprovalPageAsync(
        string path,
        string workingDirectory,
        int offset,
        int limit,
        int column,
        int maxTokens,
        CancellationToken cancellationToken)
    {
        var context = await _contextFactory.CreateAsync(path, workingDirectory, cancellationToken);
        return await ReadContentAsync(context, offset, limit, column, maxTokens, cancellationToken);
    }

    [ChatFunction("apply_patch")]
    [Description(
        """
        Apply local text-file changes using this EXACT protocol:

        *** Begin Patch
        [one or more file operations]
        *** End Patch

        ## File operations

        *** Add File: <path>
        +<new line>

        *** Delete File: <path>

        *** Update File: <path>
        [*** Move to: <destination>]
        [one or more complete hunks]

        Each resolved file path MUST appear in exactly one file operation. Paths may be relative, absolute, or `file://` URIs.
        To edit several locations in one file, use a single `*** Update File` operation and place multiple complete `@@` hunks under it. MUST in top-to-bottom source order or they will fail.

        ## Update hunks

        Every update hunk begins with exactly one complete physical header line:
        1. Bare header (for most cases): `@@`
        2. Anchored header: `@@ <exact source line BEFORE the target>`

        A bare `@@` searches forward for the first matching context/removal lines, starting at or after the previous hunk's end. Line numbers and anchors are therefore normally unnecessary.
        DO NOT use an anchored header unless you MUST begin searching after a particular occurrence, such as when identical text appears earlier in the file and MUST be skipped.
        The anchor moves the search position to immediately after that exact source line. It is not part of the hunk body and cannot itself be modified by that hunk.
        DO NOT surround anchor text with quotes. Quotes would be matched literally.
        If the source line is indented, preserve that indentation after the single separator space following `@@`.

        ## Hunk body lines

        Every hunk body line starts with EXACTLY ONE marker, otherwise it is ILLEGAL:
         : unchanged context; the line remains in the file.
        -: existing text to remove.
        +: new text to add.

        Copy leading whitespace EXACTLY AFTER the marker, especially on `-` and `+` lines.
        Matching may tolerate whitespace differences in existing lines, but `+` lines are written EXACTLY as supplied.
        Even an empty body line must have a marker.
        Every `@@` starts a new independent hunk. Every hunk must contain at least one `+` or `-` line before the next `@@`, file operation, or patch terminator.

        ## Samples

        Replace existing text:
        @@
        -old text
        +new text

        Replace existing text with an anchor:
        @@ void Reset()
        -state = 0;
        +state = 1;

        Delete existing text:
        @@
        -text to delete

        Insert after an unchanged line:
        @@
         unchanged line
        +new text

        ## Examples of Errors

        The body line starts AFTER the anchor text, not on the same line:
        @@ state = 0;
        -state = 0;
        +state = 1;

        Missing a marker on a body line:
        @@
        state = 0;
        +state = 1;

        The old text is retained:
        @@
         old text
        +new text

        ## Search and append behavior

        Each bare `@@` searches for its context/removal lines at or after the previous hunk's end. It does not automatically append content to the file.

        For an addition-only hunk, use one of these forms:
        * Use `@@ <anchor>` to insert after a specific source line.
        * To append at the end of the file, use a bare `@@` followed by additions and `*** End of File`.

        Example append:
        @@
        +new line
        *** End of File
        """)]
    [DynamicLocaleKey(
        LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_Header,
        LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_Description)]
    private async Task<string> ApplyPatchAsync(
        [FromChatServices] IChatPluginUserInterface userInterface,
        [FromChatServices] IStorageProvider storageProvider,
        [FromChatServices] ChatContext chatContext,
        [Description("The complete patch document, including the *** Begin Patch and *** End Patch markers.")]
        string? patch,
        CancellationToken cancellationToken = default
    )
    {
        LogApplyingAFilePatch(patch?.Length ?? 0);
        if (string.IsNullOrWhiteSpace(patch))
        {
            throw new HandledException(
                new ArgumentException("The apply_patch tool requires a non-empty patch.", nameof(patch)),
                LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_ErrorMessage);
        }

        PatchPlan plan;
        try
        {
            var document = PatchParser.Parse(patch);
            plan = await PatchPlanBuilder.BuildAsync(
                document,
                chatContext.WorkingDirectory,
                PatchLimits.Default,
                cancellationToken);
        }
        catch (Exception ex) when (ex is PatchParseException or PatchPlanException or PatchMatchException)
        {
            throw new HandledException(
                ex,
                LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_ErrorMessage,
                showDetails: true);
        }

        var references = CreatePatchReferences(plan);
        await userInterface.SetActivityPreviewAsync(new ChatPluginFileReferencesActivityPreview(references));

        using var review = PatchReviewSession.Create(plan);

        IReadOnlyList<PatchFileDecision> decisions;
        try
        {
            decisions = await review.ReviewAsync(
                (item, token) => RequestPatchFileDecisionAsync(userInterface, storageProvider, chatContext, item, token),
                userInterface.DisplaySink,
                cancellationToken);
        }
        catch (PatchReviewException ex)
        {
            throw new HandledException(
                ex,
                LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_ErrorMessage,
                showDetails: true);
        }

        PatchCommitResult result;
        try
        {
            result = await PatchCommitter.CommitAsync(
                plan,
                decisions,
                PatchLimits.Default,
                cancellationToken);
        }
        catch (PatchCommitException ex)
        {
            throw new HandledException(
                ex,
                LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_ErrorMessage,
                showDetails: true);
        }

        return FormatPatchCommitResult(result, plan);
    }

    private static ChatPluginFileReference[] CreatePatchReferences(PatchPlan plan)
    {
        var paths = new List<string>(plan.Files.Count * 2);
        foreach (var file in plan.Files)
        {
            paths.Add(file.SourcePath);
            if (file is PatchUpdatePlanFile update) paths.Add(update.SourceEntryPath);
            if (file is PatchMovePlanFile move)
            {
                paths.Add(move.ContentPath);
                paths.Add(move.DestinationPath);
            }
        }

        return paths
            .AsValueEnumerable()
            .Distinct(PathUtilities.SystemPathComparer)
            .Select(static path => new ChatPluginFileReference(path))
            .ToArray();
    }

    private Task<RequestConsentResult> RequestPatchFileDecisionAsync(
        IChatPluginUserInterface userInterface,
        IStorageProvider storageProvider,
        ChatContext chatContext,
        PatchReviewItem item,
        CancellationToken cancellationToken
    )
    {
        var paths = item.File is PatchMovePlanFile move ? new[] { move.SourcePath, move.DestinationPath } : new[] { item.File.ReviewPath };
        return RequestFileOperationConsentResultAsync(
            userInterface,
            storageProvider,
            chatContext,
            new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_FileOperationReview_Header),
            paths,
            () => CreatePatchReviewContent(item),
            cancellationToken);
    }

    private static ChatPluginDisplayBlock CreatePatchReviewContent(PatchReviewItem item)
    {
        if (item.File is PatchUpdatePlanFile update && !string.Equals(update.SourceEntryPath, update.SourcePath, PathUtilities.SystemPathComparison))
        {
            return new ChatPluginContainerDisplayBlock
            {
                CreatePatchPathDetailBlock(LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_Consent_RequestedPath, update.RequestedSourcePath),
                CreatePatchPathDetailBlock(LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_Consent_LinkEntryPreserved, update.SourceEntryPath),
                CreatePatchPathDetailBlock(LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_Consent_ContentTargetUpdated, update.SourcePath),
                item.DisplayBlock
            };
        }

        if (item.File is PatchDeletePlanFile { SourceLink: not null } delete)
        {
            return new ChatPluginContainerDisplayBlock
            {
                CreatePatchPathDetailBlock(LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_Consent_RequestedPath, delete.RequestedSourcePath),
                CreatePatchPathDetailBlock(LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_Consent_LinkEntryRemoved, delete.SourcePath),
                CreatePatchPathDetailBlock(LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_Consent_ReferentPreserved, delete.SourceLink.Target),
                item.DisplayBlock
            };
        }

        if (item.File is PatchMovePlanFile { SourceLink: not null } move)
        {
            return new ChatPluginContainerDisplayBlock
            {
                CreatePatchPathDetailBlock(LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_Consent_RequestedPath, move.RequestedSourcePath),
                CreatePatchPathDetailBlock(LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_Consent_ContentSourceRead, move.ContentPath),
                CreatePatchPathDetailBlock(LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_Consent_RegularDestinationWritten, move.DestinationPath),
                CreatePatchPathDetailBlock(LocaleKey.BuiltInChatPlugin_FileSystem_ApplyPatch_Consent_LinkEntryRemoved, move.SourcePath),
                item.DisplayBlock
            };
        }

        return item.DisplayBlock;
    }

    private static ChatPluginDynamicLocaleKeyDisplayBlock CreatePatchPathDetailBlock(string key, string path) =>
        new(new FormattedDynamicLocaleKey(key, new DirectLocaleKey(path)), "Muted");

    private static string FormatPatchCommitResult(PatchCommitResult result, PatchPlan plan)
    {
        var hasCommittedFile = false;
        var hasRejectedFile = false;
        var hasRejectedChange = false;
        var appliedAddedLineCount = 0;
        var appliedRemovedLineCount = 0;
        foreach (var fileResult in result.Files.AsValueEnumerable())
        {
            if (fileResult.Status is PatchCommitStatus.Committed) hasCommittedFile = true;
            if (fileResult.Status is PatchCommitStatus.RejectedByUser) hasRejectedFile = true;

            foreach (var change in fileResult.Decision.Changes.AsValueEnumerable())
            {
                if (!change.Accepted)
                {
                    hasRejectedChange = true;
                    continue;
                }

                if (fileResult.Status is not PatchCommitStatus.Committed) continue;
                appliedAddedLineCount += change.AddedLineCount;
                appliedRemovedLineCount += change.RemovedLineCount;
            }
        }

        var output = new StringBuilder(256 + result.Files.Count * 128);
        output
            .AppendLine(
                !result.Succeeded ?
                    "Patch was not fully applied." :
                    hasCommittedFile ?
                        "Patch applied successfully." :
                        "Patch completed with no file changes.")
            .Append("Applied line changes: ");
        AppendLineChangeSummary(output, appliedAddedLineCount, appliedRemovedLineCount);
        output.AppendLine(".");

        if (hasRejectedFile || hasRejectedChange)
        {
            output
                .AppendLine(
                    hasCommittedFile ?
                        "The patch parsed and matched successfully; some proposed changes were rejected during user review." :
                        "The patch parsed and matched successfully; the proposed changes were rejected during user review.")
                .AppendLine("Accepted/rejected counts below refer to review-generated text changes, not patch hunks.")
                .AppendLine("Rejected changes are user decisions, not patch syntax or matching errors, and were not written.")
                .AppendLine("Do not retry rejected changes unless the user requests it.");
        }

        AppendPatchMatchWarnings(output, plan, result);

        output.AppendLine("Files:");
        foreach (var file in result.Files)
        {
            var status = GetPatchCommitStatusText(file.Status);
            var fileAddedLineCount = 0;
            var fileRemovedLineCount = 0;
            var acceptedChangeCount = 0;
            var rejectedChangeCount = 0;
            foreach (var change in file.Decision.Changes.AsValueEnumerable())
            {
                if (change.Accepted)
                {
                    acceptedChangeCount++;
                    if (file.Status is not PatchCommitStatus.Committed) continue;
                    fileAddedLineCount += change.AddedLineCount;
                    fileRemovedLineCount += change.RemovedLineCount;
                }
                else
                {
                    rejectedChangeCount++;
                }
            }

            output.Append("- ").Append(status).Append(": ").Append(file.Path).Append(" — ");
            AppendLineChangeSummary(output, fileAddedLineCount, fileRemovedLineCount);
            if (file.Decision.Changes.Count > 0)
            {
                output
                    .Append("; review-generated changes: ")
                    .Append(acceptedChangeCount)
                    .Append(" accepted, ")
                    .Append(rejectedChangeCount)
                    .Append(" rejected");
            }

            if (file.Decision is PatchRejectedFileDecision { Reason: { Length: > 0 } rejectionReason })
            {
                output.Append(" — user reason: ").Append(rejectionReason);
            }

            if (file.Error is { Length: > 0 } errorMessage)
            {
                output.Append(" — ").Append(errorMessage);
            }

            output.AppendLine();

            foreach (var change in file.Decision.Changes.Where(static change => !string.IsNullOrWhiteSpace(change.Comment)))
            {
                var selection = change.Accepted ? "accepted" : "rejected";
                output
                    .Append("  user comment on ")
                    .Append(selection)
                    .Append(" change ")
                    .Append(change.Id.AsSpan(0, Math.Min(6, change.Id.Length)))
                    .Append(": ")
                    .AppendLine(change.Comment);
            }
        }

        if (result.Error is { Length: > 0 } && result.Files.All(static file => file.Error is null))
        {
            output.Append("Error: ").AppendLine(result.Error);
        }

        return output.TrimEnd('\r', '\n').ToString();
    }

    private static void AppendPatchMatchWarnings(StringBuilder output, PatchPlan plan, PatchCommitResult result)
    {
        if (!plan.Files.AsValueEnumerable().Any(static file => file.MatchDiagnostics.Count > 0)) return;

        var resultsByPath = result.Files.ToDictionary(
            static file => file.Path,
            PathUtilities.SystemPathComparer);
        output.AppendLine("Warnings: tolerant matching was used while planning this patch:");
        foreach (var file in plan.Files)
        {
            if (file.MatchDiagnostics.Count == 0) continue;

            var status = resultsByPath.TryGetValue(file.ReviewPath, out var fileResult) ?
                GetPatchCommitStatusText(fileResult.Status) :
                "unknown status";
            foreach (var diagnostic in file.MatchDiagnostics)
            {
                output
                    .Append("- ")
                    .Append(status)
                    .Append(": ")
                    .Append(file.ReviewPath)
                    .Append(", ")
                    .Append(IsContextMatch(diagnostic.Kind) ? "anchored hunk #" : "hunk #")
                    .Append(diagnostic.HunkNumber)
                    .Append(" (patch header line ")
                    .Append(diagnostic.HeaderLineNumber)
                    .Append(") matched ")
                    .AppendLine(DescribePatchMatchFallback(diagnostic.Kind));
            }
        }

        output
            .AppendLine("Added lines were kept exactly as supplied; tolerant matching does not repair their whitespace or punctuation.")
            .AppendLine("For committed files, re-read the affected lines and verify indentation and intended text.")
            .AppendLine("These were successful fallback matches, not patch errors. Do not retry automatically.");
    }

    private static string DescribePatchMatchFallback(PatchMatchKind kind) => kind switch
    {
        PatchMatchKind.TrailingWhitespaceFallback or PatchMatchKind.ContextTrailingWhitespaceFallback =>
            "after ignoring trailing whitespace.",
        PatchMatchKind.OuterWhitespaceFallback or PatchMatchKind.ContextOuterWhitespaceFallback =>
            "after ignoring leading and trailing whitespace.",
        PatchMatchKind.UnicodeCompatibilityFallback or PatchMatchKind.ContextUnicodeCompatibilityFallback =>
            "after normalizing compatible Unicode whitespace or punctuation.",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The match kind is not a tolerant fallback.")
    };

    private static bool IsContextMatch(PatchMatchKind kind) => kind is
        PatchMatchKind.ContextTrailingWhitespaceFallback or
        PatchMatchKind.ContextOuterWhitespaceFallback or
        PatchMatchKind.ContextUnicodeCompatibilityFallback;

    private static string GetPatchCommitStatusText(PatchCommitStatus status) => status switch
    {
        PatchCommitStatus.Committed => "committed",
        PatchCommitStatus.NoChanges => "no changes",
        PatchCommitStatus.RejectedByUser => "rejected by user",
        PatchCommitStatus.Conflict => "conflict",
        PatchCommitStatus.Failed => "failed",
        PatchCommitStatus.NotAttempted => "not attempted",
        _ => status.ToString()
    };

    private static void AppendLineChangeSummary(StringBuilder output, int addedLineCount, int removedLineCount)
    {
        output
            .Append(addedLineCount)
            .Append(' ')
            .Append(Pluralize(addedLineCount, "line", "lines"))
            .Append(" added, ")
            .Append(removedLineCount)
            .Append(' ')
            .Append(Pluralize(removedLineCount, "line", "lines"))
            .Append(" deleted");
    }

    private static async Task<FileReadPage> ReadContentAsync(
        FileHandlerContext context,
        int requestedOffset,
        int limit,
        int column,
        int maxTokens,
        CancellationToken cancellationToken)
    {
        var maxCandidateChars = Math.Max(1, maxTokens) * 4;
        var result = await context.Handler.ReadPageAsync(context, requestedOffset, limit, column, maxCandidateChars, cancellationToken);
        var path = TokenHelper.Omit(context.Path, maxTokens / 4);
        if (result.Items.Count == 0 && result.Total == 0)
        {
            return new FileReadPage($"(The file `{path}` exists, but is empty)");
        }

        if (result.Items.Count == 0)
        {
            return new FileReadPage($"(No content at {result.Unit} offset {result.Offset} in `{path}`)");
        }

        var firstLine = result.Items[0].Content;
        var isText = result.Unit == "line";
        var firstColumn = isText ? Math.Max(1, column) : 1;
        var firstIndex = firstColumn - result.FirstColumn;
        if (firstColumn > 1 && (firstIndex >= firstLine.Length || char.IsLowSurrogate(firstLine[firstIndex])))
        {
            return new FileReadPage($"(Invalid column {column} at line {result.Offset} in `{path}`. Use the column from the previous result.)");
        }

        // Keep complete numbered lines (or binary blocks) whenever possible. A handler may
        // have reached EOF even when only a prefix of its result fits in the model's page.
        var body = new StringBuilder();
        var rows = new List<(int End, int NextOffset, int? PageNumber)>();
        var firstLabelLength = 0;
        var position = result.Offset;
        int? currentPage = null;
        for (var i = 0; i < result.Items.Count; i++)
        {
            var item = result.Items[i];
            var content = item.Content.AsSpan(i == 0 ? firstIndex : 0);
            if (i > 0)
            {
                if (body.Length + content.Length > maxCandidateChars) break;
                body.AppendLine();
            }

            if (item.PageNumber != currentPage && item.PageNumber is { } page)
            {
                body.AppendLine($"[Page {page}]");
            }

            body.Append(position).Append(": ");
            if (i == 0) firstLabelLength = body.Length;
            if (content.Length > maxCandidateChars)
            {
                // Bound the tokenizer input even for a log with no line breaks.
                if (char.IsHighSurrogate(content[maxCandidateChars - 1])) maxCandidateChars--;
                body.Append(content[..maxCandidateChars]);
                break;
            }

            body.Append(content);
            if (item.UnitCount == 0) break;

            currentPage = item.PageNumber ?? currentPage;
            position += item.UnitCount;
            rows.Add((body.Length, position, currentPage));
        }

        var unitName = char.ToUpperInvariant(result.Unit[0]) + result.Unit[1..] + "s";
        var details = result.Total is { } total ? $" ({total} {result.Unit}s total)" : string.Empty;
        var columnInfo = firstColumn == 1 ? string.Empty : $", column {firstColumn}";
        var header = $"File: `{path}`. {unitName} starting at {result.Offset}{columnInfo}{details}";

        // Retain just the bounded candidate and its row boundaries, not the handler's
        // potentially much larger result. Rebudgeting must not reopen a changing file.
        var candidate = body.ToString();
        var offset = result.Offset;
        var firstPage = result.Items[0].PageNumber;
        var hasMore = result.HasMore || rows.Count < result.Items.Count;
        var metadata = result.Metadata;
        var headerTokens = TokenHelper.EstimateTokenCount(header + Metadata(result.Items[^1].PageNumber));
        return new FileReadPage(RenderPage(maxTokens), RenderPage);

        PromptNode RenderPage(int tokens)
        {
            // Leave room for the continuation, including both coordinates on a split line.
            var prefix = TokenHelper.TakeHeadTokens(candidate, tokens - headerTokens - ContinuationTokenReserve);
            var last = rows.FindLastIndex(row => row.End <= prefix.Length);
            var lastPage = firstPage;
            string? continuation;
            if (last < 0)
            {
                if (!isText || prefix.Length <= firstLabelLength)
                {
                    var cursor = firstColumn == 1 ? $"offset={offset}" : $"offset={offset}, column={firstColumn}";
                    return $"[Retry read_file separately with {cursor}.]";
                }

                // Split only when the first line cannot fit on its own. UTF-16 columns
                // also make progress through minified JSON and logs without whitespace.
                var nextColumn = firstColumn + prefix.Length - firstLabelLength;
                continuation = $"offset={offset}, column={nextColumn}";
            }
            else
            {
                var row = rows[last];
                lastPage = row.PageNumber;
                prefix = prefix[..row.End];
                continuation = last + 1 < rows.Count || hasMore ? $"offset={row.NextOffset}" : null;
            }

            var footer = continuation is null ? string.Empty : $"{Environment.NewLine}[More content is available. Continue with {continuation}.]";
            return $"{header}{Metadata(lastPage)}:{Environment.NewLine}{prefix}{Environment.NewLine}{footer}";
        }

        string Metadata(int? lastPage)
        {
            return string.Concat(metadata.Where(static item => item.Value is not null)
                .Select(item => $", {item.Key}={(item.Key == "lastPage" ? lastPage : item.Value)}"));
        }
    }

    private static async Task<string> BuildSearchOutputAsync(
        IChatPluginDisplaySink displaySink,
        List<FileContentMatch> matches,
        string pattern,
        int maxResults,
        bool limitHit
    )
    {
        var files = matches
            .AsValueEnumerable()
            .GroupBy(static match => match.Path, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new SearchFileGroup(
                group.Key,
                group
                    .AsValueEnumerable()
                    .GroupBy(static match => (match.PageNumber, match.Line))
                    .OrderBy(static line => line.Key.PageNumber)
                    .ThenBy(static line => line.Key.Line)
                    .Select(static line => new SearchLineGroup([.. line]))
                    .ToArray()))
            .ToArray();

        AllocateSearchLines(files, maxResults);
        var shownFiles = files.AsValueEnumerable().Where(static file => file.ShownCount > 0).ToArray();
        var totalLines = files.AsValueEnumerable().Sum(static file => file.Lines.Length);
        var shownLines = shownFiles.AsValueEnumerable().Sum(static file => file.ShownCount);
        var shownOccurrences = shownFiles.AsValueEnumerable()
            .Sum(static file =>
                file.Lines.AsValueEnumerable().Take(file.ShownCount).Sum(static line => line.Matches.Count));
        var qualifier = shownLines < totalLines ?
            $" (showing {shownOccurrences} {Pluralize(shownOccurrences, "occurrence", "occurrences")} on " +
            $"{shownLines} {Pluralize(shownLines, "line", "lines")} in " +
            $"{shownFiles.Length} {Pluralize(shownFiles.Length, "file", "files")})" :
            string.Empty;
        if (limitHit) qualifier += " (search limit reached)";

        var output = new StringBuilder();
        output.AppendLine(
            $"Found {matches.Count} {Pluralize(matches.Count, "occurrence", "occurrences")} on " +
            $"{totalLines} matching {Pluralize(totalLines, "line", "lines")} in " +
            $"{files.Length} {Pluralize(files.Length, "file", "files")} for \"{pattern}\"{qualifier}");

        foreach (var file in shownFiles)
        {
            var lines = new List<string>(file.ShownCount + 2) { string.Empty, file.Path };
            var locations = new HashSet<ChatPluginFileReferenceLocation>();
            foreach (var line in file.Lines.AsValueEnumerable().Take(file.ShownCount))
            {
                var first = line.Matches[0];
                var page = first.PageNumber is { } pageNumber ? $" [page {pageNumber}]" : string.Empty;
                lines.Add($"{first.Line}{page}:{BoundMatchPreview(first)}");
                foreach (var match in line.Matches.AsValueEnumerable())
                {
                    locations.Add(new ChatPluginFileReferenceLocation(match.Line, match.Column));
                }
            }

            if (file.ShownCount < file.Lines.Length)
            {
                lines.Add($"... ({file.Lines.Length - file.ShownCount} more matching line(s) in this file)");
            }

            await displaySink.AppendFileReferencesAsync(new ChatPluginFileReference(file.Path, locations: locations));
            output.AppendLine(string.Join('\n', lines));
        }

        return output.TrimEnd('\r', '\n').ToString();
    }

    private static void AllocateSearchLines(IReadOnlyList<SearchFileGroup> files, int maxResults)
    {
        var keptFiles = files.AsValueEnumerable().Take(maxResults).ToArray();
        foreach (var file in keptFiles.AsValueEnumerable()) file.ShownCount = 1;

        var remaining = maxResults - keptFiles.Length;
        var capacity = keptFiles.AsValueEnumerable().Sum(static file => file.Lines.Length - 1);
        if (remaining <= 0 || capacity <= 0) return;

        var allocations = keptFiles
            .AsValueEnumerable()
            .Select(file =>
            {
                // ReSharper disable once AccessToModifiedClosure
                var exact = (double)(file.Lines.Length - 1) / capacity * remaining;
                var added = Math.Min(file.Lines.Length - 1, (int)Math.Floor(exact));
                return new SearchLineAllocation(file, added, exact - Math.Floor(exact));
            })
            .ToArray();
        foreach (var allocation in allocations.AsValueEnumerable()) allocation.File.ShownCount += allocation.Added;

        remaining -= allocations.AsValueEnumerable().Sum(static allocation => allocation.Added);
        foreach (var allocation in allocations.AsValueEnumerable().OrderByDescending(static allocation => allocation.Remainder))
        {
            if (remaining == 0) break;
            if (allocation.File.ShownCount >= allocation.File.Lines.Length) continue;
            allocation.File.ShownCount++;
            remaining--;
        }
    }

    private static string BoundMatchPreview(FileContentMatch match)
    {
        const int maxLineLength = 600;
        const int contextBeforeLength = 150;
        const int contextAfterLength = 105;
        const int maxMatchLength = 300;
        const int headLength = (maxMatchLength + 1) / 2;
        const int tailLength = maxMatchLength - headLength;

        var preview = match.Preview.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').TrimEnd();
        if (preview.Length <= maxLineLength) return preview;

        var start = Math.Clamp(match.Column - 1, 0, preview.Length);
        var end = Math.Clamp(start + match.Length, start, preview.Length);
        var matchText = preview[start..end];
        if (matchText.Length > maxMatchLength)
        {
            matchText = $"{matchText[..headLength]}[... {matchText.Length - maxMatchLength} characters elided ...]{matchText[^tailLength..]}";
        }

        var before = preview[Math.Max(0, start - contextBeforeLength)..start];
        var after = preview[end..Math.Min(preview.Length, end + contextAfterLength)];
        return $"{before}{matchText}{after} [match at col {match.Column} · line truncated, {preview.Length:N0} chars]";
    }

    private static string Pluralize(int count, string singular, string plural) => count == 1 ? singular : plural;

    private static Regex CreateRegex(string pattern, RegexOptions options)
    {
        try
        {
            return new Regex(pattern, options, RegexTimeout);
        }
        catch (ArgumentException ex)
        {
            throw new HandledException(
                new ArgumentException($"The supplied file-name pattern is invalid: {ex.Message}", ex),
                LocaleKey.BuiltInChatPlugin_FileSystem_InvalidPattern_ErrorMessage);
        }
    }

    /// <summary>
    /// Publishes the same resolved reference to the compact preview and detailed output.
    /// </summary>
    private static async Task PublishFileReferenceAsync(
        IChatPluginUserInterface userInterface,
        ChatPluginFileReference reference,
        IDynamicLocaleKey? prefixKey = null
    )
    {
        await userInterface.SetActivityPreviewAsync(new ChatPluginFileReferencesActivityPreview([reference], prefixKey));
        await userInterface.DisplaySink.AppendFileReferencesAsync(reference);
    }

    /// <summary>
    /// Returns the effective file-operation approval after applying tool, working-directory, and
    /// persisted path rules, requesting consent only when none of those rules covers every final
    /// operation path supplied by the caller.
    /// </summary>
    private async Task<RequestConsentResult> RequestFileOperationConsentResultAsync(
        IChatPluginUserInterface userInterface,
        IStorageProvider storageProvider,
        ChatContext chatContext,
        IDynamicLocaleKey headerKey,
        string[] paths,
        Func<ChatPluginDisplayBlock>? contentFactory,
        CancellationToken cancellationToken
    )
    {
        if ((chatContext.GenerationContext?.FunctionCallContext.Value ?? FunctionCallContext.Current)?.BypassesApproval is true)
        {
            return RequestConsentResult.Accept;
        }

        var workingDirectory = chatContext.WorkingDirectory;
        var resolvedWorkingDirectory = PathUtilities.ResolvePath(workingDirectory, PathResolutionMode.FollowFinalComponent).ResolvedPath;
        if (paths.Length > 0 &&
            paths.AsValueEnumerable()
                .All(path => Path.IsPathFullyQualified(path) &&
                    resolvedWorkingDirectory is not null &&
                    PathUtilities.IsResolvedPathInsideDirectory(path, resolvedWorkingDirectory)))
        {
            return RequestConsentResult.Accept;
        }

        if (_fileSystemSettings.ArePathsApproved(paths))
        {
            return RequestConsentResult.Accept;
        }

        var content = contentFactory?.Invoke() ??
            new ChatPluginFileReferencesDisplayBlock(paths.AsValueEnumerable().Select(path => new ChatPluginFileReference(path)).ToArray())
            {
                TotalReferenceCount = paths.Length
            };

        // Build custom options
        var commonParentDirectory = PathUtilities.GetCommonParentDirectory(paths);
        var customOptions = new List<RequestConsentCustomOption>
        {
            new(
                FileSystemConsentOption.ExactPaths,
                new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_FileSystem_Consent_AllowExactPaths),
                TablerIconKind.FileCheck)
        };
        if (commonParentDirectory is not null)
        {
            customOptions.Add(
                new RequestConsentCustomOption(
                    FileSystemConsentOption.ParentDirectories,
                    new FormattedDynamicLocaleKey(
                        LocaleKey.BuiltInChatPlugin_FileSystem_Consent_AllowParentDirectories,
                        new DirectLocaleKey(commonParentDirectory)),
                    TablerIconKind.FolderCheck));
        }
        if (CanPickCustomDirectory())
        {
            customOptions.Add(
                new RequestConsentCustomOption(
                    FileSystemConsentOption.CustomDirectory,
                    new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_FileSystem_Consent_AllowCustomDirectory),
                    TablerIconKind.FolderCog));
        }

        var consent = await userInterface.RequestConsentAsync(
            Guid.CreateVersion7().ToString(), // Random, not remembered
            headerKey,
            content,
            RequestConsentRememberMasks.AllowOnce,
            customOptions,
            approvalScope: ToolApprovalScope.Create(
                "File operation",
                new ToolApprovalFileScope(paths, false),
                ToolApprovalInputJsonSerializerContext.ForPrompt.ToolApprovalFileScope),
            cancellationToken: cancellationToken);

        if (!consent || consent.CustomOption?.Key is not FileSystemConsentOption option)
        {
            return consent;
        }

        switch (option)
        {
            case FileSystemConsentOption.ExactPaths:
            {
                // TODO: Exact paths are persisted in the same syntax as user-authored globs. A
                // literal file name containing '*', '?', '[', or ']' can therefore broaden the
                // saved rule. Introduce a lossless literal-rule representation before escaping or
                // changing the persisted string format.
                foreach (var path in paths) _fileSystemSettings.AddApprovalPath(path);
                break;
            }
            case FileSystemConsentOption.ParentDirectories when commonParentDirectory is not null:
            {
                _fileSystemSettings.AddApprovalPath(CreateDirectoryApprovalPattern(commonParentDirectory));
                break;
            }
            case FileSystemConsentOption.CustomDirectory:
            {
                string? selectedDirectory;
                try
                {
                    // The picker is UI-owned. Cancellation abandons its result, not runtime cleanup.
                    var folders = await Dispatcher.UIThread.InvokeAsync(
                            async () =>
                            {
                                var options = new FolderPickerOpenOptions { AllowMultiple = false };
                                if (!commonParentDirectory.IsNullOrWhiteSpace())
                                {
                                    options.SuggestedStartLocation = await storageProvider.TryGetFolderFromPathAsync(commonParentDirectory);
                                }

                                cancellationToken.ThrowIfCancellationRequested();
                                return await storageProvider.OpenFolderPickerAsync(options);
                            },
                            DispatcherPriority.Normal,
                            cancellationToken)
                        .GetTask()
                        .Unwrap()
                        .WaitAsync(cancellationToken);
                    selectedDirectory = folders.FirstOrDefault()?.Path.LocalPath;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new HandledException(
                        new InvalidOperationException(
                            $"The user selected custom-folder approval, but the folder picker failed to open: {ex.Message} No approval was saved and the operation was not performed.",
                            ex),
                        LocaleKey.BuiltInChatPlugin_FileSystem_ConsentDenied_ErrorMessage);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (selectedDirectory.IsNullOrWhiteSpace())
                {
                    throw new HandledException(
                        new UnauthorizedAccessException(
                            "The user selected custom-folder approval and then canceled folder selection. No approval was saved and the operation was not performed."),
                        LocaleKey.BuiltInChatPlugin_FileSystem_ConsentDenied_ErrorMessage);
                }

                var selectedDirectoryResolution = PathUtilities.ResolvePath(selectedDirectory, PathResolutionMode.FollowFinalComponent);
                if (!selectedDirectoryResolution.IsSuccess)
                {
                    var failure = selectedDirectoryResolution.Failure;
                    throw new HandledException(
                        new UnauthorizedAccessException(
                            failure is null ?
                                $"The selected folder '{selectedDirectory}' could not be resolved. No approval was saved and the operation was not performed." :
                                $"The selected folder '{selectedDirectory}' could not be resolved at '{failure.Path}' ({failure.Kind}): {failure.Message} No approval was saved and the operation was not performed."),
                        LocaleKey.BuiltInChatPlugin_FileSystem_ConsentDenied_ErrorMessage);
                }

                var resolvedSelectedDirectory = selectedDirectoryResolution.ResolvedPath ??
                    throw new InvalidOperationException("Successful selected-directory resolution did not provide a final path.");
                var uncoveredPaths = paths
                    .AsValueEnumerable()
                    .Where(path => !PathUtilities.IsResolvedPathInsideDirectory(path, resolvedSelectedDirectory))
                    .ToArray();
                if (uncoveredPaths.Length > 0)
                {
                    var uncoveredPathDetails = uncoveredPaths.Length <= 10 ?
                        Environment.NewLine + "Paths outside the selected folder:" + Environment.NewLine +
                        string.Join(Environment.NewLine, uncoveredPaths.Select(static path => $"- {path}")) :
                        string.Empty;
                    throw new HandledException(
                        new UnauthorizedAccessException(
                            $"The user chose '{resolvedSelectedDirectory}' for always-allow approval, but it does not contain " +
                            $"{uncoveredPaths.Length} required operation path(s). No approval was saved and the operation was not performed." +
                            uncoveredPathDetails),
                        LocaleKey.BuiltInChatPlugin_FileSystem_ConsentDenied_ErrorMessage,
                        showDetails: true);
                }

                _fileSystemSettings.AddApprovalPath(CreateDirectoryApprovalPattern(resolvedSelectedDirectory));
                break;
            }
        }

        return consent;

        bool CanPickCustomDirectory()
        {
            try
            {
                return storageProvider.CanPickFolder;
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning(ex, "Failed to check if folder picking is supported.");
                return false;
            }
        }

        static string CreateDirectoryApprovalPattern(string path)
        {
            var normalized = FileSystemApprovalPath.Normalize(Path.GetFullPath(path));
            return normalized.TrimEnd('/') + "/**";
        }
    }

    /// <summary>
    /// Only the current batch holds the renderer. Chat and approval history keep the final
    /// page, never the captured candidate or a reference to the live file.
    /// </summary>
    internal sealed record FileReadPage(PromptNode Content, Func<int, PromptNode>? RenderPage = null);

    private enum FileSystemConsentOption
    {
        ExactPaths,
        ParentDirectories,
        CustomDirectory
    }

    /// <summary>
    /// Holds matching logical lines and their output allocation for one file.
    /// </summary>
    private sealed class SearchFileGroup(string path, SearchLineGroup[] lines)
    {
        public string Path { get; } = path;
        public SearchLineGroup[] Lines { get; } = lines;
        public int ShownCount { get; set; }
    }

    /// <summary>
    /// Groups all occurrences that share one model-facing logical line.
    /// </summary>
    private sealed class SearchLineGroup(List<FileContentMatch> matches)
    {
        public List<FileContentMatch> Matches { get; } = matches;
    }

    private readonly record struct SearchLineAllocation(SearchFileGroup File, int Added, double Remainder);

    /// <summary>
    /// Renders the path argument as a friendly file reference in the chat UI.
    /// </summary>
    private static ChatPluginDisplayBlock? CreateFilePreview(FunctionCallContent content)
    {
        return content.Arguments?.TryGetString("path", out var path) == true ?
            new ChatPluginFileReferencesDisplayBlock(new ChatPluginFileReference(path)) :
            null;
    }

    [LoggerMessage(LogLevel.Debug, "Searching files in path: {Path} with pattern: {SearchPattern}, skip: {Skip}, maxCount: {MaxCount}")]
    partial void LogSearchingFilesInPath(string path, string searchPattern, int skip, int maxCount);

    [LoggerMessage(
        LogLevel.Debug,
        "Searching file content in path: {Path} with pattern: {SearchPattern}, isRegex: {IsRegex}, ignoreCase: {IgnoreCase}, filePattern: {FilePattern}")]
    partial void LogSearchingFileContentInPath(string path, string searchPattern, bool isRegex, bool ignoreCase, string filePattern);

    [LoggerMessage(LogLevel.Debug, "Reading file at path: {Path}, offset: {Offset}, limit: {Limit}")]
    partial void LogReadingFileAtPath(string path, int offset, int limit);

    [LoggerMessage(LogLevel.Debug, "Applying a file patch with {CharacterCount} characters")]
    partial void LogApplyingAFilePatch(int characterCount);
}
