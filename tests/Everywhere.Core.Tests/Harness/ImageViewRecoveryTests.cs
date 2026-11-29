using System.Net;
using System.Runtime.CompilerServices;
using Avalonia.Headless.NUnit;
using Everywhere.AI;
using Everywhere.AI.Prompts;
using Everywhere.Automation;
using Everywhere.Chat;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Cloud;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Core.I18N;
using Everywhere.Core.Tests.Chat;
using Everywhere.Core.Tests.Statistics;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.ProcessIsolation.Hosting;
using Everywhere.ProcessIsolation.Roles;
using Everywhere.ProcessIsolation.Rpc;
using Everywhere.ProcessIsolation.Watchdog;
using Everywhere.Skills;
using Everywhere.Statistics;
using Everywhere.Storage;
using Tabler.Avalonia;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SkiaSharp;
using MEAI = Microsoft.Extensions.AI;

namespace Everywhere.Core.Tests.Harness;

public sealed class ImageViewRecoveryTests
{
    [AvaloniaTest]
    public Task Generate_WhenImagesExceedPayloadLimit_UnloadsOnlyOlderOccurrencesBeforeRetryAndAfterReload()
    {
        return VerifyImageRecoveryAsync(shouldRejectLatestBatch: false);
    }

    [AvaloniaTest]
    public Task Generate_WhenLatestImageBatchStillExceedsLimit_ContinuesWithExplicitReferences()
    {
        return VerifyImageRecoveryAsync(shouldRejectLatestBatch: true);
    }

    private static async Task VerifyImageRecoveryAsync(bool shouldRejectLatestBatch)
    {
        using var images = new TestImages();
        using var database = ChatTestDatabase.Create();
        var dbFactory = database.Factory;
        var storage = new ChatTurnStorage(dbFactory);
        var blobStorage = new BlobStorage(dbFactory);
        GetBlobBasePath(blobStorage) = images.BlobDirectory.FullName;
        var jpegPath = images.Jpeg.Path;
        var largePath = images.Large.Path;

        var serviceProvider = Substitute.For<IServiceProvider>();
        var settings = new Settings(serviceProvider);
        settings.Plugin.ApprovalMode = ToolApprovalMode.FullAccess;
        var specializations = new AssistantSpecializationResolver(
            new AssistantCatalog(Substitute.For<IPresetModelProvider>(), Substitute.For<IOfficialModelProvider>()),
            settings);
        using var essential = new EssentialPlugin(settings, specializations, blobStorage);
        await using var pluginManager = new ChatPluginManager(
            serviceProvider, [essential], settings, Substitute.For<IRuntimeManager>(), NullLogger<ChatPluginManager>.Instance);
        await using var manager = new ChatContextManager(
            settings,
            storage,
            new PersistentState(new InMemoryKeyValueStorage()),
            NullLogger<ChatContextManager>.Instance);
        var root = manager.Current;
        var data = root.Data;

        var attachment = await FileAttachment.CreateAsync(jpegPath, "image/jpeg");
        var first = data.StartTurn(new UserChatMessage("Inspect the older image", [attachment]));
        await manager.FlushPendingChatAsync(root, CancellationToken.None);
        var olderImage = ChatImage.Read(jpegPath);
        using var olderStream = new MemoryStream(olderImage.Bytes, writable: false);
        var olderBlob = await blobStorage.StorageBlobAsync(olderStream, olderImage.MimeType);
        var olderPreview = new FileAttachment(attachment.HeaderKey, olderBlob.LocalPath, olderBlob.Sha256, olderImage.MimeType);
        var earlierTool = new FunctionCallChatMessage(TablerIconKind.Photo, new DirectLocaleKey("View images"));
        earlierTool.AddCall(new ToolCallRecord("view_image", "essential", "old-view", null));
        earlierTool.AddResult(new ToolResultRecord("view_image", "essential", "old-view", new ViewImageFunctionResult(
        [
            ViewImageItem.FromPreparedImage(jpegPath, olderPreview, olderImage)
        ])));
        var olderAssistant = new AssistantChatMessage();
        olderAssistant.AddSpan(new AssistantChatMessageFunctionCallSpan(earlierTool));
        var shared = data.Append(first, olderAssistant);
        var alternative = data.Append(shared, new UserChatMessage("Other branch", []), shouldSelectChild: false);
        var user = data.Append(shared, new UserChatMessage("Look at the old image again and compare the large one", []));
        var assistant = data.Append(user, new AssistantChatMessage { IsBusy = true });

        var requests = new List<MEAI.ChatMessage[]>();
        var wasOffloadSavedBeforeRetry = false;
        var client = Substitute.For<MEAI.IChatClient>();
        client.GetStreamingResponseAsync(
                Arg.Any<IEnumerable<MEAI.ChatMessage>>(), Arg.Any<MEAI.ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => RespondAsync(call.ArgAt<IEnumerable<MEAI.ChatMessage>>(0).ToArray()));
        var configuration = new AdvancedAssistantConfiguration
        {
            ModelId = "image-test",
            SupportsToolCall = true,
            InputModalities = Modalities.Text | Modalities.Image
        };
        var assistantSettings = new CustomAssistant { Configuration = configuration };
        var factory = Substitute.For<IModelSessionFactory>();
        factory.Create(Arg.Any<Assistant>()).Returns(_ => new TestSession(configuration, client));
        using var visual = new ChatVisualService(new UnusedHostConnectionSource());
        var chatService = new ChatService(
            manager, pluginManager, factory, specializations, blobStorage, settings, Substitute.For<IPromptService>(),
            Substitute.For<ISkillPromptProvider>(), Substitute.For<IStatisticsRecorder>(), visual,
            Substitute.For<IVisualContextScanEffect>(), serviceProvider, NullLogger<ChatService>.Instance);

        await root.ExecuteAsync(async token =>
        {
            var result = await chatService.GenerateAsync(
                root, assistantSettings, assistant, CompressionBoundary.Before(user),
                systemPromptOverride: "Compare the images.", enableNotifications: false, cancellationToken: token);
            Assert.That(result.Error, Is.Null);
            var expectedReply = shouldRejectLatestBatch ? "I need to view fewer images at a time." : "Comparison completed.";
            Assert.That(result.Output, Is.EqualTo(expectedReply));
        });

        var original = await File.ReadAllBytesAsync(jpegPath);
        var imageCounts = requests.Select(history => ImagesIn(history).Length).ToArray();
        var expectedCounts = shouldRejectLatestBatch ? new[] { 1, 3, 2, 0 } : [1, 3, 2];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(wasOffloadSavedBeforeRetry, Is.True);
            Assert.That(imageCounts, Is.EqualTo(expectedCounts));
            Assert.That(ImagesIn(requests[2])[0].Data.ToArray(), Is.EqualTo(original));
            Assert.That(ImagesIn(requests[2])[0].MediaType, Is.EqualTo("image/jpeg"));
            Assert.That(requests[2].SelectMany(message => message.Contents).OfType<MEAI.TextContent>().Select(item => item.Text),
                Has.Some.Contains("Image omitted to fit the request").And.Contains("old-view"));
            if (shouldRejectLatestBatch)
            {
                Assert.That(requests[^1].SelectMany(message => message.Contents).OfType<MEAI.TextContent>().Select(item => item.Text),
                    Has.Some.Contains("Image omitted to fit the request").And.Contains("new-view"));
            }
        }

        await manager.FlushPendingChatAsync(root, CancellationToken.None);
        await File.WriteAllTextAsync(jpegPath, "The source file changed after the image was viewed.");
        await using var reopened = await storage.LoadContextAsync(data.Metadata.Id);
        foreach (var turn in reopened.Data.SelectedTurns)
        {
            await reopened.EnsureTurnLoadedAsync(turn);
        }

        var loaded = (AssistantChatMessage)(reopened.Data.FindNode(assistant.Id)?.Message ?? throw new AssertionException("Missing response."));
        var loadedCall = loaded.Spans.OfType<AssistantChatMessageFunctionCallSpan>().Single().Items.Single();
        var viewed = loadedCall.Results.Single().Result as ViewImageFunctionResult ?? throw new AssertionException("Missing image result.");
        var entries = viewed.Items;
        var resized = (ViewImageItem.Success)entries[2];
        var registeredFile = await blobStorage.QueryBlobAsync(attachment.Sha256);
        var state = loadedCall.Capture();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registeredFile?.LocalPath, Is.EqualTo(jpegPath));
            Assert.That(((ViewImageItem.Success)entries[0]).Preview.FilePath, Is.Not.EqualTo(jpegPath));
            Assert.That(entries.Select(item => item.GetType()),
                Is.EqualTo(new[] { typeof(ViewImageItem.Success), typeof(ViewImageItem.Failure), typeof(ViewImageItem.Success) }));
            Assert.That(entries.Select(item => item.SourcePath), Is.EqualTo(new[] { jpegPath, string.Empty, largePath }));
            Assert.That(((ViewImageItem.Failure)entries[1]).ErrorMessageKey,
                Is.EqualTo(new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Essential_ViewImage_EmptyPath)));
            Assert.That(resized.OriginalWidth, Is.EqualTo(2400));
            Assert.That(resized.Width, Is.EqualTo(1920));
            Assert.That(resized.Height, Is.EqualTo(320));
            Assert.That(state.ImageViews.Single(), Is.SameAs(viewed));
            Assert.That(state.DisplayBlocks, Is.Empty);
            Assert.That(state.HasDetails, Is.True);
        }

        var renderer = Substitute.For<IPromptRenderer>();
        var reopenedHistory = await ChatHistoryBuilder.BuildChatHistoryAsync(
            renderer, "system", reopened.Data.SelectedNodes, -1, configuration.InputModalities, 0);
        var alternativeNode = reopened.Data.FindNode(alternative.Id) ?? throw new AssertionException("Missing alternate branch.");
        await reopened.EnsureTurnLoadedAsync(alternativeNode.Turn);
        var alternativeHistory = await ChatHistoryBuilder.BuildChatHistoryAsync(
            renderer, "system", reopened.Data.GetPathTo(alternativeNode), -1, configuration.InputModalities, 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ImagesIn(reopenedHistory), Has.Length.EqualTo(expectedCounts[^1]));
            Assert.That(ImagesIn(alternativeHistory), Has.Length.EqualTo(1));
            Assert.That(ImagesIn(alternativeHistory)[0].Data.ToArray(), Is.EqualTo(original));
        }

        async IAsyncEnumerable<MEAI.ChatResponseUpdate> RespondAsync(MEAI.ChatMessage[] history)
        {
            requests.Add(history);
            switch (requests.Count)
            {
                case 1:
                {
                    var arguments = new Dictionary<string, object?> { ["paths"] = new[] { jpegPath, string.Empty, largePath } };
                    yield return new MEAI.ChatResponseUpdate
                    {
                        Role = MEAI.ChatRole.Assistant,
                        Contents = [new MEAI.FunctionCallContent("new-view", "view_image", arguments)]
                    };
                    yield break;
                }
                case 2:
                {
                    throw new HttpRequestException("Request too large", null, HttpStatusCode.RequestEntityTooLarge);
                }
                case 3:
                {
                    await using var db = await dbFactory.CreateDbContextAsync();
                    wasOffloadSavedBeforeRetry = await db.Nodes.AnyAsync(node =>
                        node.ChatContextId == data.Metadata.Id && node.MessageKind == ChatMessageKind.ImageOffload);
                    if (shouldRejectLatestBatch)
                    {
                        throw new HttpRequestException("Request too large", null, HttpStatusCode.RequestEntityTooLarge);
                    }

                    break;
                }
                case 4 when shouldRejectLatestBatch:
                {
                    break;
                }
                default:
                {
                    throw new AssertionException("The image request was retried more than necessary.");
                }
            }

            var reply = shouldRejectLatestBatch ? "I need to view fewer images at a time." : "Comparison completed.";
            yield return new MEAI.ChatResponseUpdate(MEAI.ChatRole.Assistant, reply);
        }
    }

    [AvaloniaTest]
    public async Task CreateScope_SelectsViewImageOverloadByInputModality_AndRespectsDisableRule()
    {
        var provider = Substitute.For<IServiceProvider>();
        var settings = new Settings(provider);
        using var essential = new EssentialPlugin(
            settings,
            new AssistantSpecializationResolver(
                new AssistantCatalog(Substitute.For<IPresetModelProvider>(), Substitute.For<IOfficialModelProvider>()),
                settings),
            Substitute.For<IBlobStorage>());
        await using var manager = new ChatPluginManager(
            provider, [essential], settings, Substitute.For<IRuntimeManager>(), NullLogger<ChatPluginManager>.Instance);
        await using var root = new RootChatContext(new ChatData(), null);

        var visionScope = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration { InputModalities = Modalities.Text | Modalities.Image },
            root,
            root.Data.RootNode,
            null,
            CancellationToken.None);
        var visionViewImage = visionScope.Plugins.Single().Functions.Single(f => f.Name == "view_image");

        var textScope = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration { InputModalities = Modalities.Text },
            root,
            root.Data.RootNode,
            null,
            CancellationToken.None);
        var textViewImage = textScope.Plugins.Single().Functions.Single(f => f.Name == "view_image");

        var disabledRulesets = new ToolRulesetsPipeline(
        [
            new ObservableToolRulesets
            {
                [ToolSettingsKey.ForFunction(essential, essential.GetChatFunctions().Single(f => f.Name == "view_image"))] = false
            }
        ]);
        var disabledVisionScope = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration { InputModalities = Modalities.Text | Modalities.Image },
            root,
            root.Data.RootNode,
            disabledRulesets,
            CancellationToken.None);
        var disabledTextScope = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration { InputModalities = Modalities.Text },
            root,
            root.Data.RootNode,
            disabledRulesets,
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HasPromptProperty(visionViewImage), Is.False);
            Assert.That(HasPromptProperty(textViewImage), Is.True);
            Assert.That(visionScope.Declarations.Single(d => d.Name == "view_image").JsonSchema.GetRawText(), Does.Not.Contain("\"prompt\""));
            Assert.That(textScope.Declarations.Single(d => d.Name == "view_image").JsonSchema.GetRawText(), Does.Contain("\"prompt\""));
            Assert.That(disabledVisionScope.Plugins.Single().Functions.Any(f => f.Name == "view_image"), Is.False);
            Assert.That(disabledTextScope.Plugins.Single().Functions.Any(f => f.Name == "view_image"), Is.False);
        }

        static bool HasPromptProperty(ChatFunction function) =>
            function.Function.JsonSchema.TryGetProperty("properties", out var properties) &&
            properties.TryGetProperty("prompt", out _);
    }

    [AvaloniaTest]
    public async Task ContextPrefixState_WithEssentialScope_KeepsSteadyPrefixAndResetsWhenImageModalityChanges()
    {
        var provider = Substitute.For<IServiceProvider>();
        var settings = new Settings(provider);
        using var essential = new EssentialPlugin(
            settings,
            new AssistantSpecializationResolver(
                new AssistantCatalog(Substitute.For<IPresetModelProvider>(), Substitute.For<IOfficialModelProvider>()),
                settings),
            Substitute.For<IBlobStorage>());
        await using var manager = new ChatPluginManager(
            provider, [essential], settings, Substitute.For<IRuntimeManager>(), NullLogger<ChatPluginManager>.Instance);
        await using var root = new RootChatContext(new ChatData(), null);

        var textScope1 = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration { InputModalities = Modalities.Text }, root, root.Data.RootNode, null, CancellationToken.None);
        var textScope2 = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration { InputModalities = Modalities.Text }, root, root.Data.RootNode, null, CancellationToken.None);
        var visionScope = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration { InputModalities = Modalities.Text | Modalities.Image }, root, root.Data.RootNode, null, CancellationToken.None);

        var prefixState = new ContextPrefixState();
        var identity = new ContextPrefixIdentity("openai", "gpt-test", true, null, null);
        var t0 = DateTimeOffset.UtcNow;
        var history = new List<MEAI.ChatMessage>
        {
            new(MEAI.ChatRole.System, "System"),
            new(MEAI.ChatRole.User, "Hi")
        };

        var res1 = prefixState.Apply(history, textScope1, identity, t0);
        var res2 = prefixState.Apply(history, textScope2, identity, t0.AddSeconds(1));
        var res3 = prefixState.Apply(history, visionScope, identity, t0.AddSeconds(2));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(res1.HasResetEpoch, Is.True);
            Assert.That(res2.HasResetEpoch, Is.False);
            Assert.That(res3.HasResetEpoch, Is.True);
        }
    }

    [AvaloniaTest]
    public async Task CreateScope_WithTerminalPlugin_ResolvesDynamicShellDescriptionAndCachesRuntimeFunction()
    {
        var provider = Substitute.For<IServiceProvider>();
        var settings = new Settings(provider);
        using var terminal = new TerminalPlugin(settings, Substitute.For<IWatchdogManager>(), NullLogger<TerminalPlugin>.Instance);
        await using var manager = new ChatPluginManager(
            provider, [terminal], settings, Substitute.For<IRuntimeManager>(), NullLogger<ChatPluginManager>.Instance);
        await using var root = new RootChatContext(new ChatData(), null);
        var configuration = new AdvancedAssistantConfiguration { InputModalities = Modalities.Text };

        var scope1 = await manager.CreateScopeAsync(configuration, root, root.Data.RootNode, null, CancellationToken.None);
        var scope2 = await manager.CreateScopeAsync(configuration, root, root.Data.RootNode, null, CancellationToken.None);

        var function1 = scope1.Plugins.SingleOrDefault()?.Functions.SingleOrDefault(f => f.Name == "execute_in_terminal");
        var function2 = scope2.Plugins.SingleOrDefault()?.Functions.SingleOrDefault(f => f.Name == "execute_in_terminal");
        if (function1 is null)
        {
            Assert.Ignore("No supported shell detected in this environment.");
            return;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(function1.Function.Description, Does.Contain("Executes command in"));
            Assert.That(function2, Is.SameAs(function1));
        }
    }

    [AvaloniaTest]
    public async Task DelegatedViewImage_WhenMainModelLacksImages_ReturnsAnalysisAndPublishesDisplayBlocks()
    {
        using var images = new TestImages();
        var blobStorage = Substitute.For<IBlobStorage>();
        var provider = Substitute.For<IServiceProvider>();
        var settings = new Settings(provider);
        settings.SystemAssistant.ImageUnderstanding = new ManualHybridAssistant
        {
            Assistant = new Assistant
            {
                Configuration = new AdvancedAssistantConfiguration
                {
                    ModelId = "vision-helper",
                    InputModalities = Modalities.Text | Modalities.Image
                }
            }
        };

        using var essential = new EssentialPlugin(
            settings,
            new AssistantSpecializationResolver(
                new AssistantCatalog(Substitute.For<IPresetModelProvider>(), Substitute.For<IOfficialModelProvider>()),
                settings),
            blobStorage);
        await using var manager = new ChatPluginManager(
            provider, [essential], settings, Substitute.For<IRuntimeManager>(), NullLogger<ChatPluginManager>.Instance);
        await using var root = new RootChatContext(new ChatData(), null);

        var scope = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration { InputModalities = Modalities.Text }, root, root.Data.RootNode, null, CancellationToken.None);
        var viewImageFunction = scope.Plugins.Single().Functions.Single(f => f.Name == "view_image");

        var expectedPath = images.Jpeg.Path;
        var chatService = Substitute.For<IChatService>();
        chatService.AnalyzeImagesAsync(
                root,
                Arg.Any<Assistant>(),
                Arg.Is<IReadOnlyList<ChatImageInput>>(list => list.Count == 1 && list[0].SourcePath == expectedPath),
                "Find the save button",
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("Button labeled Save in top right"));

        var displaySink = new ChatPluginDisplaySink();
        var userInterface = Substitute.For<IChatPluginUserInterface>();
        userInterface.DisplaySink.Returns(new RecordingDisplaySink(displaySink));

        var mainAssistant = new CustomAssistant
        {
            Configuration = new AdvancedAssistantConfiguration { ModelId = "text-only", InputModalities = Modalities.Text }
        };
        var services = new ServiceCollection()
            .AddSingleton(chatService)
            .AddSingleton(userInterface)
            .AddSingleton<Assistant>(mainAssistant)
            .AddSingleton<ChatContext>(root)
            .BuildServiceProvider();

        var result = await viewImageFunction.Function.InvokeAsync(
            new MEAI.AIFunctionArguments(new Dictionary<string, object?>
            {
                ["paths"] = new[] { expectedPath },
                ["prompt"] = "Find the save button"
            })
            {
                Services = services
            },
            CancellationToken.None) as string;

        await blobStorage.DidNotReceiveWithAnyArgs().StorageBlobAsync(null!, cancellationToken: CancellationToken.None);

        var fileReferencesBlock = displaySink.OfType<ChatPluginFileReferencesDisplayBlock>().Single();
        var markdownBlock = displaySink.OfType<ChatPluginMarkdownDisplayBlock>().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo("Button labeled Save in top right"));
            Assert.That(fileReferencesBlock.References.Select(r => r.FullPath).Single(), Is.EqualTo(expectedPath));
            Assert.That(markdownBlock.MarkdownBuilder.ToString(), Is.EqualTo("Button labeled Save in top right"));
        }
    }

    [AvaloniaTest]
    public async Task DelegatedViewImage_WhenVisionCapabilityMissingOrFails_ThrowsActionableHandledException()
    {
        using var images = new TestImages();
        var blobStorage = Substitute.For<IBlobStorage>();
        var provider = Substitute.For<IServiceProvider>();
        var settings = new Settings(provider);
        using var essential = new EssentialPlugin(
            settings,
            new AssistantSpecializationResolver(
                new AssistantCatalog(Substitute.For<IPresetModelProvider>(), Substitute.For<IOfficialModelProvider>()),
                settings),
            blobStorage);
        await using var manager = new ChatPluginManager(
            provider, [essential], settings, Substitute.For<IRuntimeManager>(), NullLogger<ChatPluginManager>.Instance);
        await using var root = new RootChatContext(new ChatData(), null);

        var scope = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration { InputModalities = Modalities.Text }, root, root.Data.RootNode, null, CancellationToken.None);
        var viewImageFunction = scope.Plugins.Single().Functions.Single(f => f.Name == "view_image");

        var chatService = Substitute.For<IChatService>();
        var userInterface = Substitute.For<IChatPluginUserInterface>();
        userInterface.DisplaySink.Returns(Substitute.For<IChatPluginDisplaySink>());

        var mainAssistant = new CustomAssistant
        {
            Configuration = new AdvancedAssistantConfiguration { ModelId = "text-only", InputModalities = Modalities.Text }
        };
        var services = new ServiceCollection()
            .AddSingleton(chatService)
            .AddSingleton(userInterface)
            .AddSingleton<Assistant>(mainAssistant)
            .AddSingleton<ChatContext>(root)
            .BuildServiceProvider();

        Task<object?> InvokeAsync() => viewImageFunction.Function.InvokeAsync(
                new MEAI.AIFunctionArguments(new Dictionary<string, object?>
                {
                    ["paths"] = new[] { images.Jpeg.Path },
                    ["prompt"] = "Describe"
                })
                {
                    Services = services
                },
                CancellationToken.None)
            .AsTask();

        // Case 1: Auto finds no vision model.
        settings.SystemAssistant.ImageUnderstanding = new AutoHybridAssistant();
        var autoEx = await Assert.ThrowsAsync<HandledException>(InvokeAsync);
        Assert.That(autoEx!.FriendlyMessageKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Essential_ViewImage_NoVisionAssistant)));

        // Case 2: Manual ImageUnderstanding assistant does not have Image input enabled.
        settings.SystemAssistant.ImageUnderstanding = new ManualHybridAssistant
        {
            Assistant = new Assistant
            {
                Configuration = new AdvancedAssistantConfiguration
                {
                    ModelId = "manual-no-image",
                    InputModalities = Modalities.Text
                }
            }
        };
        var disabledEx = await Assert.ThrowsAsync<HandledException>(InvokeAsync);
        Assert.That(
            disabledEx!.FriendlyMessageKey,
            Is.EqualTo(new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Essential_ViewImage_ImageUnderstandingModalityDisabled)));

        // Case 3: Image input enabled, but model actually rejects images at runtime.
        settings.SystemAssistant.ImageUnderstanding = new ManualHybridAssistant
        {
            Assistant = new Assistant
            {
                Configuration = new AdvancedAssistantConfiguration
                {
                    ModelId = "fake-vision",
                    InputModalities = Modalities.Text | Modalities.Image
                }
            }
        };
        chatService.AnalyzeImagesAsync(
                root,
                Arg.Any<Assistant>(),
                Arg.Any<IReadOnlyList<ChatImageInput>>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new HttpRequestException("Images are not supported by this model."));
        var failedEx = await Assert.ThrowsAsync<HandledException>(InvokeAsync);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failedEx!.FriendlyMessageKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Essential_ViewImage_AnalysisFailed)));
            Assert.That(failedEx.Message, Does.Contain("Settings -> System Assistant -> Image Understanding"));
            Assert.That(failedEx.Message, Does.Contain("fake-vision"));
        }
    }

    [Test]
    public void Read_WhenPngFitsLimits_PreservesBytes()
    {
        using var file = new TempImageFile();
        WriteImage(file.Path, SKEncodedImageFormat.Png, 24, 16);
        var prepared = ChatImage.Read(file.Path);
        Assert.That(prepared.Bytes, Is.EqualTo(File.ReadAllBytes(file.Path)));
    }

    private static MEAI.DataContent[] ImagesIn(IEnumerable<MEAI.ChatMessage> history)
    {
        return history.SelectMany(message => message.Contents).OfType<MEAI.DataContent>().ToArray();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_blobBasePath")]
    private static extern ref string GetBlobBasePath(BlobStorage storage);

    private static void WriteImage(string path, SKEncodedImageFormat format, int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var encoded = bitmap.Encode(format, 92);
        using var file = File.Create(path);
        encoded.SaveTo(file);
    }

    private sealed class TestImages : IDisposable
    {
        public TempImageFile Jpeg { get; } = new();
        public TempImageFile Large { get; } = new();
        public DirectoryInfo BlobDirectory { get; } = Directory.CreateTempSubdirectory("Everywhere-ImageView-");

        public TestImages()
        {
            WriteImage(Jpeg.Path, SKEncodedImageFormat.Jpeg, 24, 16);
            WriteImage(Large.Path, SKEncodedImageFormat.Png, 2400, 400);
        }

        public void Dispose()
        {
            Jpeg.Dispose();
            Large.Dispose();
            BlobDirectory.Delete(recursive: true);
        }
    }

    private sealed class TempImageFile : IDisposable
    {
        public string Path { get; } = System.IO.Path.GetTempFileName();

        public void Dispose()
        {
            File.Delete(Path);
        }
    }

    private sealed class TestSession(AssistantConfiguration configuration, MEAI.IChatClient client)
        : ModelSession(configuration, new ModelConnection(ModelProviderSchema.OpenAI, "https://test.invalid", null, new HttpClient(), null, 0))
    {
        public override MEAI.IChatClient ChatClient => client;
        public override string Dialect => "openai";
    }

    private sealed class RecordingDisplaySink(ChatPluginDisplaySink inner) : IChatPluginDisplaySink
    {
        public Task AppendBlockAsync(ChatPluginDisplayBlock block)
        {
            inner.AppendBlock(block);
            return Task.CompletedTask;
        }

        public Task AppendBlocksAsync(IEnumerable<ChatPluginDisplayBlock> blocks)
        {
            inner.AppendBlocks(blocks);
            return Task.CompletedTask;
        }
    }

    internal sealed class UnusedHostConnectionSource : IHostConnectionSource
    {
        public ValueTask<RpcConnection> GetConnectionAsync(ProcessRole role, CancellationToken cancellationToken)
        {
            throw new AssertionException("Local image views do not require the automation host.");
        }

        public IAsyncEnumerable<RpcConnection> WatchConnectionsAsync(ProcessRole role, CancellationToken cancellationToken)
        {
            throw new AssertionException("Local image views do not require the automation host.");
        }
    }
}
