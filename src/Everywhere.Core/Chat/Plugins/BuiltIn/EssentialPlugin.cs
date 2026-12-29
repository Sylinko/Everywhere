using System.ComponentModel;
using System.Text;
using System.Text.Json.Serialization;
using Avalonia.Media;
using Everywhere.AI;
using Everywhere.AI.Prompts;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Harness;
using Everywhere.Statistics;
using Everywhere.Storage;
using KubaiIcons.Avalonia;
using Tabler.Avalonia;

namespace Everywhere.Chat.Plugins.BuiltIn;

/// <summary>
/// Provides essential functionalities for chat interactions.
/// e.g., run_subagent, manage_todo, etc.
/// </summary>
public sealed class EssentialPlugin : BuiltInChatPlugin
{
    /// <inheritdoc />
    public override IDynamicLocaleKey HeaderKey { get; } = new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Essential_Header);

    /// <inheritdoc />
    public override IDynamicLocaleKey DescriptionKey { get; } = new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Essential_Description);

    /// <inheritdoc />
    public override TablerIconKind? Icon => TablerIconKind.Tools;

    /// <inheritdoc />
    public override ChatPluginBeautifulIcon? BeautifulIcon { get; } =
        new ChatPluginBeautifulIcon.KubaiLayered(KubaiLayeredIconKind.Toolbox, Color.FromRgb(0x63, 0x66, 0xF1));

    private readonly SystemAssistantSettings _systemAssistantSettings;
    private readonly AssistantSpecializationResolver _assistantSpecializationResolver;
    private readonly IBlobStorage _blobStorage;
    private readonly NativeChatFunction _directViewImageFunction;
    private readonly NativeChatFunction _delegatedViewImageFunction;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    private enum TodoAction
    {
        Reset,
        Update,
        Read,
        Clear
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    private enum BackgroundJobAction
    {
        List,
        Output,
        Stop
    }

    public EssentialPlugin(
        Settings settings,
        AssistantSpecializationResolver assistantSpecializationResolver,
        IBlobStorage blobStorage
    ) : base("essential")
    {
        _systemAssistantSettings = settings.SystemAssistant;
        _assistantSpecializationResolver = assistantSpecializationResolver;
        _blobStorage = blobStorage;

        _directViewImageFunction = new NativeChatFunction(
            (Func<ChatContext, string[], CancellationToken, Task<ViewImageFunctionResult>>)ViewImageAsync,
            ChatFunctionPermissions.FileRead,
            TablerIconKind.Photo,
            supportsBackgrounding: true);
        _delegatedViewImageFunction = new NativeChatFunction(
            (Func<IChatService, Assistant, IChatPluginUserInterface, ChatContext, string[], string, CancellationToken, Task<string>>)ViewImageAsync,
            ChatFunctionPermissions.FileRead,
            TablerIconKind.Photo,
            supportsBackgrounding: true);

        _functionsSource.Edit(list =>
        {
            list.Add(
                new NativeChatFunction(
                    RunSubagentAsync,
                    ChatFunctionPermissions.None,
                    TablerIconKind.Robot)
                {
                    Backgrounding = ToolBackgroundingPolicy.AllowIndependent
                });
            list.Add(
                new NativeChatFunction(
                    ManageTodoAsync,
                    ChatFunctionPermissions.None,
                    TablerIconKind.ListCheck));
            list.Add(
                new NativeChatFunction(
                    ManageBackgroundJobsAsync,
                    ChatFunctionPermissions.None,
                    icon: TablerIconKind.Stack2)
                {
                    ExecutionMode = ToolExecutionMode.Control
                });
            list.Add(
                new NativeChatFunction(
                    AskUserQuestionAsync,
                    ChatFunctionPermissions.None,
                    TablerIconKind.UserQuestion));
            list.Add(_directViewImageFunction);
        });
    }

    /// <inheritdoc />
    public override ValueTask<IReadOnlyList<ChatFunction>> GetAvailableFunctionsAsync(
        AssistantConfiguration configuration,
        CancellationToken cancellationToken
    )
    {
        if (configuration.InputModalities.HasFlag(Modalities.Image))
        {
            return ValueTask.FromResult<IReadOnlyList<ChatFunction>>(_functionsSource.Items);
        }

        IReadOnlyList<ChatFunction> adapted = [];
        _functionsSource.Edit(list =>
        {
            var copy = new ChatFunction[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                copy[i] = ReferenceEquals(list[i], _directViewImageFunction) ? _delegatedViewImageFunction : list[i];
            }

            adapted = copy;
        });

        return ValueTask.FromResult(adapted);
    }

    [ChatFunction("run_subagent")]
    [Description(
        """
        Launch an isolated subagent to handle self-contained complex tasks autonomously, such as multi-file research, investigation, or parallelizable subtasks that would otherwise clutter the main context.
        The subagent has access to the same tools except it CANNOT call run_subagent.
        Each invocation is stateless and cannot see the parent conversation, so include all necessary context, constraints, file paths, and expected output format in the prompt.
        Set runInBackground to true for independent or parallelizable subtasks that do not need to block the current turn.
        """)]
    [DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Essential_RunSubagent_Header, LocaleKey.BuiltInChatPlugin_Essential_RunSubagent_Description)]
    private async Task<string> RunSubagentAsync(
        [FromChatServices] IChatService chatService,
        [FromChatServices] Assistant assistant,
        [FromChatServices] IChatPluginUserInterface userInterface,
        [FromChatServices] IChatPluginExecutionContext executionContext,
        [FromChatServices] ChatContext chatContext,
        [Description("Self-contained task instructions for the subagent, including objective, relevant context, constraints, and expected output format.")]
        string prompt,
        [Description("A concise title for the agent's task")] string title,
        [Description(
            "Set true to start the subagent in the background and return a job ID immediately; " +
            "you will be notified automatically with a <background-job> message when it completes. " +
            "Leave false (default) to wait for the result in the foreground when you need it before continuing.")]
        bool runInBackground = false,
        CancellationToken cancellationToken = default
    )
    {
        // Fork a temporary chat context for the subagent
        var (nestedContext, userNode, assistantNode) = await chatContext.DispatchAsync(() =>
        {
            var child = chatContext.CreateNested(title);
            var user = child.Data.StartTurn(new UserChatMessage(prompt, []));
            var assistantMessage = new AssistantChatMessage();
            return (child, user, child.Data.Append(assistantMessage));
        });
        var forkedChatContext = nestedContext.Data;

        // Display the chat data in the UI
        if (!runInBackground)
        {
            await userInterface.SetActivityPreviewAsync(new ChatPluginSubagentActivityPreview(forkedChatContext));
        }

        await userInterface.DisplaySink.AppendSubagentAsync(forkedChatContext);

        var specializedAssistant = _assistantSpecializationResolver.Resolve(_systemAssistantSettings.SubagentAssistant, assistant);

        if (runInBackground)
        {
            executionContext.TryMoveToBackground(BackgroundMode.Independent);
        }

        // The subagent has its own ChatData and FunctionCallContext. Do not let the parent
        // tool's ambient invocation context leak into nested kernel-service resolution while the
        // child generation is waiting for model output or user consent.
        using var parentFunctionCallContextScope = FunctionCallContext.SuppressCurrent(FunctionCallContext.Current?.GenerationContext);
        var generationResult = default(ChatGenerationResult);
        try
        {
            await nestedContext.ExecuteAsync(
                async childToken =>
                {
                    // Liveness starts only after work admission. GenerateAsync owns its completion.
                    await nestedContext.DispatchAsync(() => ((AssistantChatMessage)assistantNode.Message).IsBusy = true);
                    generationResult = await chatService.GenerateAsync(
                        nestedContext,
                        specializedAssistant,
                        assistantNode,
                        CompressionBoundary.Before(userNode),
                        systemPromptOverride: DefaultPrompts.SubagentSystemPrompt,
                        enableNotifications: false,
                        purpose: StatisticsModelInvocationPurpose.SubagentResponse,
                        cancellationToken: childToken);
                },
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (executionContext.IsBackgrounded) PublishPartialOutput();
            if (cancellationToken.IsCancellationRequested) throw;
            if (executionContext.IsBackgrounded) throw new OperationCanceledException("The subagent was stopped.");

            throw new OperationCanceledException(
                "The subagent was stopped. Partial output: " +
                forkedChatContext.SelectedNodes.AsValueEnumerable().Select(node => node.Message).OfType<AssistantChatMessage>().LastOrDefault());
        }

        if (generationResult?.Error is { } error)
        {
            var reason = "The subagent failed: " + error.Message;
            if (executionContext.IsBackgrounded)
            {
                PublishPartialOutput();
            }
            else
            {
                reason += ". Partial output: " + generationResult.Output;
            }

            throw new HandledException(
                new Exception(reason, error),
                error.GetFriendlyMessage());
        }

        return generationResult?.Output ?? string.Empty;

        void PublishPartialOutput()
        {
            var replies = forkedChatContext.SelectedNodes
                .Select(node => node.Message)
                .OfType<AssistantChatMessage>()
                .Select(message => message.ToString())
                .Where(text => !string.IsNullOrWhiteSpace(text));
            var text = string.Join('\n', replies);
            if (text.Length > 0) executionContext.SetPartialOutput(ToolContentResult.PartialText(text));
        }
    }

    [ChatFunction("manage_todo")]
    [Description("Manage a temporary todo list for complex or multi-step tasks.")]
    [DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Essential_ManageTodoList_Header, LocaleKey.BuiltInChatPlugin_Essential_ManageTodoList_Description)]
    private static async Task<string> ManageTodoAsync(
        [FromChatServices] ChatContext chatContext,
        [FromChatServices] IChatPluginDisplaySink displaySink,
        [Description(
            """
            Use reset to replace the complete list, update to change existing items by ID, read to inspect the list, and clear to remove all items.
            Prefer update for progress changes so the complete list does not need to be sent again. Update never adds or removes items.
            """)]
        TodoAction action,
        [Description(
            """
            Todo items for reset or update; omit for read and clear.
            For reset, provide every item with id and title. For update, provide only existing IDs and fields to change; omitted fields stay unchanged.
            Use a JSON array, not a string containing JSON.
            """)]
        List<ChatPluginTodoItem>? items = null
    )
    {
        switch (action)
        {
            case TodoAction.Reset when items == null:
            {
                throw new HandledFunctionInvokingException(
                    HandledFunctionInvokingExceptionType.ArgumentMissing,
                    nameof(items),
                    new ArgumentException("items is required for reset action.", nameof(items)));
            }
            case TodoAction.Reset:
            {
                var ids = new HashSet<int>();
                foreach (var item in items)
                {
                    if (item.Title is null)
                    {
                        throw new HandledFunctionInvokingException(
                            HandledFunctionInvokingExceptionType.ArgumentError,
                            nameof(items),
                            new ArgumentException("Every item must have a title for reset action.", nameof(items)));
                    }

                    if (!ids.Add(item.Id))
                    {
                        throw new HandledFunctionInvokingException(
                            HandledFunctionInvokingExceptionType.ArgumentError,
                            nameof(items),
                            new ArgumentException($"Todo item ID {item.Id} is duplicated.", nameof(items)));
                    }
                }

                await chatContext.DispatchAsync(() =>
                {
                    chatContext.UserInterfaceBroker.TodoItems.SourceList.Reset(
                        items.Select(static item => item.Status is not null ?
                            item :
                            item with
                            {
                                Status = ChatPluginTodoStatus.NotStarted
                            }));
                });
                await displaySink.AppendDynamicLocaleKeyAsync(
                    new FormattedDynamicLocaleKey(
                        LocaleKey.BuiltInChatPlugin_Essential_ManageTodoList_Reset,
                        new DirectLocaleKey(items.Count)));

                return $"Reset: {items.Count} item{(items.Count == 1 ? string.Empty : "s")}.";
            }
            case TodoAction.Update when items == null:
            {
                throw new HandledFunctionInvokingException(
                    HandledFunctionInvokingExceptionType.ArgumentMissing,
                    nameof(items),
                    new ArgumentException("items is required for update action.", nameof(items)));
            }
            case TodoAction.Update when items.Count == 0:
            {
                throw new HandledFunctionInvokingException(
                    HandledFunctionInvokingExceptionType.ArgumentError,
                    nameof(items),
                    new ArgumentException("At least one item must be provided for update action.", nameof(items)));
            }
            case TodoAction.Update:
            {
                HandledFunctionInvokingException? error = null;
                await chatContext.DispatchAsync(() =>
                {
                    chatContext.UserInterfaceBroker.TodoItems.SourceList.Edit(list =>
                    {
                        var ids = new HashSet<int>();
                        foreach (var item in items)
                        {
                            if (!ids.Add(item.Id))
                            {
                                error = new HandledFunctionInvokingException(
                                    HandledFunctionInvokingExceptionType.ArgumentError,
                                    nameof(items),
                                    new ArgumentException($"Todo item ID {item.Id} is duplicated in update action.", nameof(items)));
                                return;
                            }

                            if (list.AsValueEnumerable().All(i => i.Id != item.Id))
                            {
                                error = new HandledFunctionInvokingException(
                                    HandledFunctionInvokingExceptionType.ArgumentError,
                                    nameof(items),
                                    new ArgumentException(
                                        $"Todo item ID {item.Id} does not exist and cannot be added by update action.",
                                        nameof(items)));
                                return;
                            }
                        }

                        foreach (var item in items)
                        {
                            for (var index = 0; index < list.Count; index++)
                            {
                                if (list[index].Id != item.Id) continue;

                                var currentItem = list[index];
                                list[index] = currentItem with
                                {
                                    Title = item.Title ?? currentItem.Title,
                                    Description = item.Description ?? currentItem.Description,
                                    Status = item.Status ?? currentItem.Status
                                };
                                break;
                            }
                        }
                    });
                });

                if (error != null)
                {
                    throw error;
                }

                await displaySink.AppendDynamicLocaleKeyAsync(
                    new FormattedDynamicLocaleKey(
                        LocaleKey.BuiltInChatPlugin_Essential_ManageTodoList_Update,
                        new DirectLocaleKey(items.Count)));

                return $"Updated: {string.Join(", ", items.Select(static item => $"#{item.Id}"))}.";
            }
            case TodoAction.Read:
            {
                var stringBuilder = new StringBuilder();
                var list = chatContext.UserInterfaceBroker.TodoItems.SourceList.Items;
                await displaySink.AppendDynamicLocaleKeyAsync(
                    new FormattedDynamicLocaleKey(
                        LocaleKey.BuiltInChatPlugin_Essential_ManageTodoList_Read,
                        new DirectLocaleKey(list.Count)));

                stringBuilder.Append("Todo (").Append(list.Count).AppendLine(")");

                foreach (var item in list)
                {
                    stringBuilder
                        .Append("- ")
                        .Append(
                            item.Status switch
                            {
                                null or ChatPluginTodoStatus.NotStarted => "[ ]",
                                ChatPluginTodoStatus.InProgress => "[~]",
                                ChatPluginTodoStatus.Completed => "[x]",
                                _ => "[?]"
                            })
                        .Append(" #")
                        .Append(item.Id)
                        .Append(' ')
                        .AppendLine((item.Title ?? string.Empty).ReplaceLineEndings(" ").Trim());

                    if (!string.IsNullOrWhiteSpace(item.Description))
                    {
                        foreach (var line in item.Description.Trim().ReplaceLineEndings("\n").Split('\n'))
                        {
                            stringBuilder.Append("  > ").AppendLine(line);
                        }
                    }
                }

                return stringBuilder.TrimEnd().ToString();
            }
            case TodoAction.Clear:
            {
                await chatContext.DispatchAsync(() => chatContext.UserInterfaceBroker.TodoItems.SourceList.Clear());
                await displaySink.AppendDynamicLocaleKeyAsync(new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Essential_ManageTodoList_Clear));
                return "Cleared todo list.";
            }
            default:
            {
                throw new HandledFunctionInvokingException(
                    HandledFunctionInvokingExceptionType.ArgumentError,
                    nameof(action),
                    new ArgumentException("Invalid action.", nameof(action)));
            }
        }
    }

    [ChatFunction("ask_user_question")]
    [Description(
        "Use this tool to ask the user a small number of clarifying questions before proceeding. " +
        "Provide the questions array with concise headers and prompts. " +
        "Use options for fixed choices, set multiSelect when multiple selections are allowed.")]
    [DynamicLocaleKey(
        LocaleKey.BuiltInChatPlugin_Essential_AskUserQuestion_Header,
        LocaleKey.BuiltInChatPlugin_Essential_AskUserQuestion_Description)]
    private async static Task<IReadOnlyDictionary<string, ChatPluginQuestionAnswer>> AskUserQuestionAsync(
        [FromChatServices] IChatPluginUserInterface userInterface,
        [Description("The questions to present to the user. Each question is shown as a separate page.")]
        IReadOnlyList<ChatPluginQuestion> questions,
        CancellationToken cancellationToken
    )
    {
        if (questions.Count == 0)
        {
            throw new HandledFunctionInvokingException(
                HandledFunctionInvokingExceptionType.ArgumentError,
                nameof(questions),
                new ArgumentException("At least one question must be provided.", nameof(questions)));
        }

        await userInterface.DisplaySink.AppendDynamicLocaleKeyAsync(
            new FormattedDynamicLocaleKey(
                LocaleKey.BuiltInChatPlugin_Essential_AskUserQuestion_Prompt,
                new DirectLocaleKey(questions.Count)));

        var answers = await userInterface.AskQuestionAsync(questions, cancellationToken);
        if (answers.Count != questions.Count)
        {
            throw new HandledFunctionInvokingException(
                HandledFunctionInvokingExceptionType.InvalidResult,
                "The number of answers does not match the number of questions.");
        }

        var result = new Dictionary<string, ChatPluginQuestionAnswer>(answers.Count);
        for (var i = 0; i < answers.Count; i++)
        {
            var question = questions[i];
            var answer = answers[i];
            result[question.Id] = answer;
        }

        return result;
    }

    [ChatFunction("view_image")]
    [Description(
        """
        View still images from local files, including image attachments. Pass up to 8 paths in the order you want to compare them.
        Large images are resized automatically. If small details are unreadable, crop the relevant region into a separate file and view that file.
        """)]
    [DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Essential_ViewImage_Header, LocaleKey.BuiltInChatPlugin_Essential_ViewImage_Description)]
    private async Task<ViewImageFunctionResult> ViewImageAsync(
        [FromChatServices] ChatContext chatContext,
        [Description("Local paths or file:// URIs. Relative paths resolve against the working directory.")]
        string[] paths,
        CancellationToken cancellationToken
    )
    {
        ValidateImagePaths(paths);

        var items = new List<ViewImageItem>(paths.Length);
        string? workingDirectory = null;
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path))
            {
                items.Add(ViewImageItem.EmptyPath(path));
                continue;
            }

            var localPath = path;
            try
            {
                workingDirectory ??= chatContext.WorkingDirectory;
                localPath = LocalFileHandler.ExpandLocalPath(localPath, workingDirectory);
                var image = ChatImage.Read(localPath);
                using var stream = new MemoryStream(image.Bytes, writable: false);
                var blob = await _blobStorage.StorageBlobAsync(stream, image.MimeType, cancellationToken: cancellationToken);
                var preview = new FileAttachment(
                    new DirectLocaleKey(Path.GetFileName(localPath)),
                    blob.LocalPath,
                    blob.Sha256,
                    image.MimeType);
                items.Add(ViewImageItem.FromPreparedImage(localPath, preview, image));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or HandledException)
            {
                items.Add(ViewImageItem.FromError(localPath, error));
            }
        }

        return new ViewImageFunctionResult(items);
    }

    [ChatFunction("view_image")]
    [Description(
        """
        Inspect still images from local files, including image attachments, using the Image Understanding vision assistant.
        Pass up to 8 paths in the order you want to inspect or compare them, along with a prompt describing what to look for.
        Large images are resized automatically. If small details are unreadable, crop the relevant region into a separate file and view that file.
        """)]
    [DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Essential_ViewImage_Header, LocaleKey.BuiltInChatPlugin_Essential_ViewImage_Description)]
    private async Task<string> ViewImageAsync(
        [FromChatServices] IChatService chatService,
        [FromChatServices] Assistant assistant,
        [FromChatServices] IChatPluginUserInterface userInterface,
        [FromChatServices] ChatContext chatContext,
        [Description("Local paths or file:// URIs. Relative paths resolve against the working directory.")]
        string[] paths,
        [Description("Specific question, focus area, or instructions describing what the vision assistant should inspect or extract from the image(s).")]
        string prompt,
        CancellationToken cancellationToken
    )
    {
        var (visionAssistant, isExplicitlyConfigured, _) =
            _assistantSpecializationResolver.ResolveDetailed(_systemAssistantSettings.ImageUnderstandingAssistant, assistant);
        if (!visionAssistant.Configuration.InputModalities.HasFlag(Modalities.Image))
        {
            if (isExplicitlyConfigured)
            {
                throw new HandledException(
                    new InvalidOperationException(
                        $"The configured Image Understanding assistant ('{visionAssistant.Configuration.ModelId}') does not have Image input enabled. " +
                        "If this model supports image input, enable Image input in Settings -> System Assistant -> Image Understanding, or select a vision-capable model."),
                    LocaleKey.BuiltInChatPlugin_Essential_ViewImage_ImageUnderstandingModalityDisabled);
            }

            throw new HandledException(
                new InvalidOperationException(
                    "Neither the current assistant nor an auto-selected Image Understanding assistant supports image input. " +
                    "Switch to a multimodal assistant or configure a vision-capable model in Settings -> System Assistant -> Image Understanding."),
                LocaleKey.BuiltInChatPlugin_Essential_ViewImage_NoVisionAssistant);
        }

        ValidateImagePaths(paths);
        var batch = LoadImagesForAnalysis(chatContext, paths, cancellationToken);
        if (batch.Images.Count == 0)
        {
            return string.Join(Environment.NewLine, batch.Failures);
        }

        var references = batch.Images.Select(static item => new ChatPluginFileReference(item.SourcePath)).ToArray();
        await userInterface.SetActivityPreviewAsync(new ChatPluginFileReferencesActivityPreview(references));
        await userInterface.DisplaySink.AppendFileReferencesAsync(references);

        string analysis;
        try
        {
            analysis = await chatService.AnalyzeImagesAsync(chatContext, visionAssistant, batch.Images, prompt, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new HandledException(
                new InvalidOperationException(
                    $"The Image Understanding assistant ('{visionAssistant.Configuration.ModelId}') failed to analyze the image(s): {ex.Message}. " +
                    "If this model does not actually support image input, verify or change it in Settings -> System Assistant -> Image Understanding.",
                    ex),
                ex is HandledException handled
                    ? handled.FriendlyMessageKey
                    : new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Essential_ViewImage_AnalysisFailed));
        }

        if (!string.IsNullOrWhiteSpace(analysis))
        {
            var block = new ChatPluginMarkdownDisplayBlock();
            block.MarkdownBuilder.Append(analysis);
            await userInterface.DisplaySink.AppendBlockAsync(block);
        }

        if (batch.Failures.Count == 0)
        {
            return analysis;
        }

        var failureSummary = string.Join(Environment.NewLine, batch.Failures);
        return string.IsNullOrWhiteSpace(analysis)
            ? failureSummary
            : $"{failureSummary}{Environment.NewLine}{Environment.NewLine}{analysis}";
    }

    private static void ValidateImagePaths(string[] paths)
    {
        if (paths is null || paths.Length is < 1 or > 8)
        {
            throw new HandledException(
                new ArgumentException("Provide between 1 and 8 image paths.", nameof(paths)),
                LocaleKey.BuiltInChatPlugin_Essential_ViewImage_PathCount);
        }
    }

    private static LoadedImageBatch LoadImagesForAnalysis(
        ChatContext chatContext,
        string[] paths,
        CancellationToken cancellationToken
    )
    {
        var images = new List<ChatImageInput>(paths.Length);
        var failures = new List<string>();
        string? workingDirectory = null;
        for (var index = 0; index < paths.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = paths[index];
            if (string.IsNullOrWhiteSpace(path))
            {
                failures.Add($"{index + 1}. {path}: Could not view image: The image path is empty.");
                continue;
            }

            var localPath = path;
            try
            {
                workingDirectory ??= chatContext.WorkingDirectory;
                localPath = LocalFileHandler.ExpandLocalPath(localPath, workingDirectory);
                images.Add(new ChatImageInput(localPath, ChatImage.Read(localPath)));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or HandledException)
            {
                failures.Add($"{index + 1}. {localPath}: Could not view image: {error.Message}");
            }
        }

        return new LoadedImageBatch(images, failures);
    }

    [ChatFunction("manage_background_jobs")]
    [Description(
        """
        List, inspect live output from, or stop background jobs started during this chat session.
        Use list to inspect queued, running and completed jobs; use output with jobId to read live output.
        Use stop with jobId to cancel a queued or running job. Stopping a running job does not guarantee immediate exit.
        Use this only when you genuinely need to check live progress or cancel a job; do not poll in a loop waiting for completion, as finished jobs notify you automatically.
        """)]
    [DynamicLocaleKey(
        LocaleKey.BuiltInChatPlugin_Essential_ManageBackgroundJobs_Header,
        LocaleKey.BuiltInChatPlugin_Essential_ManageBackgroundJobs_Description)]
    private static string ManageBackgroundJobsAsync(
        [FromChatServices] ChatContext chatContext,
        [Description("Action to perform: list, output, or stop.")] BackgroundJobAction action,
        [Description("Target background job ID (required for output and stop actions).")] string? jobId = null
    )
    {
        var manager = chatContext.Root.BackgroundJobs;
        switch (action)
        {
            case BackgroundJobAction.List:
            {
                var jobs = manager.ListJobs();
                if (jobs.Count == 0)
                {
                    return "No background jobs have been started in this session.";
                }

                var builder = new StringBuilder();
                foreach (var job in jobs)
                {
                    var status = job.Status;
                    builder
                        .Append(job.JobId)
                        .Append(" | ")
                        .Append(status)
                        .Append(" | ")
                        .Append(job.ToolName)
                        .Append(" | ")
                        .AppendLine(job.Label);
                }

                return builder.TrimEnd().ToString();
            }
            case BackgroundJobAction.Output:
            {
                if (string.IsNullOrWhiteSpace(jobId))
                {
                    throw new HandledFunctionInvokingException(
                        HandledFunctionInvokingExceptionType.ArgumentMissing,
                        nameof(jobId),
                        new ArgumentException("jobId is required for output action.", nameof(jobId)));
                }

                if (!manager.TryGetJob(jobId.Trim(), out var job))
                {
                    return $"Background job '{jobId}' was not found.";
                }

                var status = job.Status;
                var liveOutput = job.ReadLiveOutput();
                var builder = new StringBuilder();
                builder.AppendLine($"Job: {job.JobId} ({job.ToolName}) [{status}] - {job.Label}");
                if (!string.IsNullOrWhiteSpace(liveOutput))
                {
                    builder.AppendLine(liveOutput);
                }
                else if (!job.IsCompleted)
                {
                    builder.AppendLine("(no output yet)");
                }

                if (!job.IsCompleted)
                {
                    var spilledOutputs = job.GetSpilledOutputs();
                    if (spilledOutputs.Count > 0)
                    {
                        builder.AppendLine(ToolOutputWriter.FormatLiveSpillSummaries(spilledOutputs, chatContext.WorkingDirectory));
                    }
                }

                return builder.TrimEnd().ToString();
            }
            case BackgroundJobAction.Stop:
            {
                if (string.IsNullOrWhiteSpace(jobId))
                {
                    throw new HandledFunctionInvokingException(
                        HandledFunctionInvokingExceptionType.ArgumentMissing,
                        nameof(jobId),
                        new ArgumentException("jobId is required for stop action.", nameof(jobId)));
                }

                var normalizedId = jobId.Trim();
                if (!manager.TryGetJob(normalizedId, out var job))
                {
                    return $"Background job '{jobId}' was not found.";
                }

                return manager.TryStopJob(normalizedId) ?
                    $"Stop requested for background job '{job.JobId}' ({job.Label})." :
                    $"Background job '{job.JobId}' is already completed.";
            }
            default:
            {
                throw new HandledFunctionInvokingException(
                    HandledFunctionInvokingExceptionType.ArgumentError,
                    nameof(action),
                    new ArgumentOutOfRangeException(nameof(action), action, "Invalid background job action."));
            }
        }
    }

    private sealed record LoadedImageBatch(IReadOnlyList<ChatImageInput> Images, IReadOnlyList<string> Failures);
}
