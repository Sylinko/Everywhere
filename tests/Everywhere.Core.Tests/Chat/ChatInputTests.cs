using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using DynamicData;
using DynamicData.Binding;
using Everywhere.AI;
using Everywhere.AI.Prompts;
using Everywhere.Automation;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Cloud;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Core.I18N;
using Everywhere.Core.Tests.Statistics;
using Everywhere.Database;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.Interop;
using Everywhere.Messages;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.ProcessIsolation.Hosting;
using Everywhere.ProcessIsolation.Roles;
using Everywhere.ProcessIsolation.Rpc;
using Everywhere.Skills;
using Everywhere.Statistics;
using Everywhere.Storage;
using Everywhere.StrategyEngine;
using Everywhere.TextSelection;
using Everywhere.ViewModels;
using Everywhere.Views;
using MessagePack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ShadUI;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;

namespace Everywhere.Core.Tests.Chat;

public sealed partial class ChatContextManagerIncrementalLoadingTests
{
    // A selection creates its own chat. It must not consume the unsent composer's text,
    // clear its singleton storage slot, or make New Chat abandon that input.
    [AvaloniaTest]
    public async Task NewDraft_WhenSelectionStartsAnotherChat_ReturnsToSameInputAndHandsOffOnSend()
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);
        await using var manager = CreateManager(storage);
        using var lifetime = new System.Reactive.Disposables.CompositeDisposable();
        var service = Substitute.For<IChatService>();
        service.SendMessageAsync(Arg.Any<ChatContext>(), Arg.Any<UserChatMessage>(), Arg.Any<Assistant?>())
            .Returns(call =>
            {
                var context = call.ArgAt<ChatContext>(0);
                return context.TryStartAsync(
                    () => context.Data.StartTurn(call.ArgAt<UserChatMessage>(1)),
                    (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token),
                    IExceptionHandler.DangerouslyIgnoreAllException);
            });
        service.SubmitMessageAsync(
                Arg.Any<ChatContext>(),
                Arg.Any<UserChatMessage>(),
                Arg.Any<CustomAssistant?>(),
                Arg.Any<ChatInputDeliveryMode>())
            .Returns(call => service.SendMessageAsync(call.Arg<ChatContext>(), call.Arg<UserChatMessage>(), call.Arg<CustomAssistant?>()));
        service.EditAsync(Arg.Any<ChatContext>(), Arg.Any<ChatMessageNode>(), Arg.Any<UserChatMessage>())
            .Returns(call =>
            {
                var context = call.ArgAt<ChatContext>(0);
                return context.TryStartAsync(
                    () => context.Data.CreateBranchOn(call.ArgAt<ChatMessageNode>(1), call.ArgAt<UserChatMessage>(2)),
                    (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token),
                    IExceptionHandler.DangerouslyIgnoreAllException);
            });
        var initialStrategy = new Strategy { Id = "default", NameKey = new DirectLocaleKey("Default") };
        var attachmentStrategy = new Strategy { Id = "attachment", NameKey = new DirectLocaleKey("With attachment") };
        var strategies = Substitute.For<IStrategyEngine>();
        strategies.GetStrategies(Arg.Any<StrategyContext>()).Returns(call =>
            call.Arg<StrategyContext>().Attachments.Count == 0 ? new[] { initialStrategy } : new[] { attachmentStrategy });
        var composer = CreateComposer(manager, service, lifetime, strategies);
        // Regression: empty attachment lists must initialize strategy cards on both chats.
        await ExpectStrategyAsync(composer, initialStrategy);
        var original = manager.Current;
        var draft = original.Input.ActiveDraft;
        composer.ChatInputAreaText = "unfinished question";
        var selection = new TextSelectionAttachment("selected text");
        var unrelated = new TextAttachment(new DirectLocaleKey("note"), "keep this attachment");
        draft.AttachmentsSource.AddRange([selection, unrelated]);
        await ExpectStrategyAsync(composer, attachmentStrategy);
        await manager.FlushPendingSavesAsync();
        Assert.That((await storage.ReadNewChatInputAsync(CancellationToken.None))?.ChatId, Is.EqualTo(original.Data.Metadata.Id));

        Assert.That(await composer.SendTextSelectionMessageAsync(new UserChatMessage("selection question", [selection]), null), Is.True);
        await manager.FlushPendingSavesAsync();
        var independent = manager.Current;
        Assert.That(independent, Is.Not.SameAs(original));
        Assert.That(composer.ChatInputAreaText, Is.Null.Or.Empty);
        await ExpectStrategyAsync(composer, initialStrategy);
        var retained = await storage.ReadNewChatInputAsync(CancellationToken.None);
        Assert.That(retained?.Snapshot.Draft.Text, Is.EqualTo("unfinished question"));
        Assert.That(retained?.ChatId, Is.EqualTo(original.Data.Metadata.Id));
        Assert.That(draft.AttachmentsSource.Items, Is.EqualTo(new[] { unrelated }));

        manager.CreateNewCommand.Execute(null);
        Assert.That(manager.Current, Is.SameAs(original));
        Assert.That(original.Input.ActiveDraft, Is.SameAs(draft));
        Assert.That(composer.ChatInputAreaText, Is.EqualTo("unfinished question"));
        await ExpectStrategyAsync(composer, attachmentStrategy);
        manager.CreateNewCommand.Execute(null);
        Assert.That(manager.Current, Is.SameAs(original));

        var admission = original.TryDeferWorkWhenIdle() ?? throw new AssertionException("The draft must be idle before submission.");
        Task sending;
        try
        {
            sending = composer.SendMessageCommand.ExecuteAsync(composer.ChatInputAreaText);
            Assert.That(sending.IsCompleted, Is.False);
            Assert.That(draft.Text, Is.EqualTo("unfinished question"));
            Assert.That(composer.RemoveAttachmentCommand.CanExecute(unrelated), Is.False);
            await manager.FlushPendingSavesAsync();
            Assert.That((await storage.ReadNewChatInputAsync(CancellationToken.None))?.Snapshot.Draft.Text, Is.EqualTo("unfinished question"));
            await SelectAsync(manager, independent);
            independent.Input.Draft.Text = "another chat's input";
        }
        finally
        {
            admission.SetResult();
        }
        await sending.WaitAsync(TimeSpan.FromSeconds(5));
        await manager.FlushPendingSavesAsync();
        Assert.That(await storage.ReadNewChatInputAsync(CancellationToken.None), Is.Null);
        Assert.That(original.Data.Metadata.IsPersisted, Is.True);
        Assert.That(original.IsBusy, Is.True, "Publication must not wait for generation to finish.");
        Assert.That(composer.ChatInputAreaText, Is.EqualTo("another chat's input"));
        await SelectAsync(manager, original);
        Assert.That(composer.ChatInputAreaText, Is.Null.Or.Empty);

        // A continued edit must retain later input and follow the published branch. Canceling
        // before admission opens must still retain the accepted user message.
        await original.StopAsync();
        original.ResumeAfterStop();
        original.Input.Draft.Text = "ordinary input";
        composer.EditMessageNodeCommand.Execute(original.Data.SelectedNodes[^1]);
        var editingDraft = original.Input.ActiveDraft;
        editingDraft.Text = "edited question";
        var editAdmission = original.TryDeferWorkWhenIdle() ?? throw new AssertionException("The edit must start idle.");
        Task editing;
        try
        {
            editing = composer.SendMessageCommand.ExecuteAsync(editingDraft.Text);
            editingDraft.Text = "edited question with later input";
            composer.CancelEditing();
            Assert.That(original.Input.ActiveDraft, Is.SameAs(editingDraft));
            original.Cancel();
        }
        finally
        {
            editAdmission.SetResult();
        }
        await editing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(original.Input.ActiveDraft, Is.SameAs(editingDraft));
        Assert.That(editingDraft.Text, Is.EqualTo("edited question with later input"));
        Assert.That(original.Input.Edit?.NodeId, Is.EqualTo(original.Data.SelectedNodes[^1].Id));
        Assert.That(original.Input.Draft.Text, Is.EqualTo("ordinary input"));
        composer.CancelEditing();

        // An import started on A must stay with A even when navigation occurs during hashing,
        // including every file in the same drag/drop batch.
        var path = Path.Combine(Path.GetTempPath(), $"chat-import-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(path, "imported text");
            var importing = composer.AddFilesFromDragDropAsync([path, path], CancellationToken.None);
            manager.CreateNewCommand.Execute(null);
            await importing;
            Assert.That(original.Input.Draft.AttachmentsSource.Items.OfType<FileAttachment>().Count(), Is.EqualTo(2));
            Assert.That(manager.Current.Input.ActiveDraft.AttachmentsSource.Count, Is.Zero);
        }
        finally
        {
            File.Delete(path);
        }

        static async Task SelectAsync(ChatContextManager manager, RootChatContext context)
        {
            manager.CurrentMetadata = context.Data.Metadata;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await manager.WhenValueChanged(owner => owner.Current)
                .Where(current => ReferenceEquals(current, context)).Take(1).ToTask(timeout.Token);
        }

        static async Task ExpectStrategyAsync(ChatWindowViewModel composer, Strategy expected)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await composer.WhenValueChanged(model => model.StrategiesSnapshot)
                .Where(snapshot => snapshot is { Count: 1 } && ReferenceEquals(snapshot[0], expected))
                .Take(1)
                .ToTask(timeout.Token);
        }
    }

    [AvaloniaTest]
    public async Task Input_WhenRestarted_RestoresExistingEditAndSavesDraftOnFirstSend()
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);
        ChatMetadata metadata;
        Guid nodeId;
        Guid newChatId;
        DateTimeOffset modified;
        await using (var manager = CreateManager(storage))
        {
            var existing = manager.Current;
            var node = await existing.DispatchAsync(() => existing.Data.StartTurn(new UserChatMessage("original question", [])));
            metadata = existing.Data.Metadata;
            nodeId = node.Id;
            modified = metadata.DateModified;
            await manager.FlushPendingSavesAsync();
            existing.Input.Draft.Text = "ordinary draft";
            existing.Input.BeginEdit(node);
            existing.Input.ActiveDraft.Text = "partially edited question";
            manager.CreateNewCommand.Execute(null);
            newChatId = manager.Current.Data.Metadata.Id;
            manager.Current.Input.Draft.Text = "new unsent question";
        }

        await using var restored = CreateManager(storage);
        await restored.InitializeAsync(CancellationToken.None);
        var draft = restored.Current;
        var text = draft.Input.Draft.Text ?? throw new AssertionException("Missing restored draft text.");
        Assert.That(draft.Data.Metadata.Id, Is.EqualTo(newChatId));
        Assert.That(text, Is.EqualTo("new unsent question"));
        Assert.That(draft.Data.HasHistory, Is.False);
        var existingContext = await restored.LoadChatContextAsync(metadata) ?? throw new AssertionException("Missing saved chat.");
        Assert.That(existingContext.Input.Edit?.NodeId, Is.EqualTo(nodeId));
        Assert.That(existingContext.Input.ActiveDraft.Text, Is.EqualTo("partially edited question"));
        existingContext.Input.EndEdit();
        Assert.That(existingContext.Input.ActiveDraft.Text, Is.EqualTo("ordinary draft"));
        await using var db = files.Factory.CreateDbContext();
        Assert.That(await db.Chats.CountAsync(), Is.EqualTo(1));
        Assert.That((await db.Chats.AsNoTracking().SingleAsync()).UpdatedAt, Is.EqualTo(modified));
        Assert.That(await db.SyncPending.CountAsync(), Is.Zero);

        // The restored input has a chat ID, but its first message still needs a new graph root.
        await draft.DispatchAsync(() => draft.Data.StartTurn(new UserChatMessage(text, [])));
        await restored.FlushPendingSavesAsync();

        var saved = await storage.GetChatContextAsync(draft.Data.Metadata, CancellationToken.None);
        await using var reopened = new RootChatContext(saved, storage);
        var turn = saved.SelectedTurns.Single();
        await reopened.EnsureTurnLoadedAsync(turn, CancellationToken.None);
        Assert.That(((UserChatMessage)turn.UserNode.Message).Content, Is.EqualTo(text));
    }

    [AvaloniaTest]
    public async Task PendingInputs_WhenRestarted_RestoresPausedQueueAndPreservesLegacyThreeElementSnapshot()
    {
        var legacyBytes = MessagePackSerializer.Serialize((
            new ChatInputDraftSnapshot("legacy", [], null),
            (Guid?)null,
            (ChatInputDraftSnapshot?)null));
        var legacyRestored = MessagePackSerializer.Deserialize<ChatInputSnapshot>(legacyBytes);
        Assert.Multiple(() =>
        {
            Assert.That(legacyRestored.Draft.Text, Is.EqualTo("legacy"));
            Assert.That(legacyRestored.PendingInputs, Is.Null);
        });

        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);
        ChatMetadata metadata;
        Guid firstPendingId;
        await using (var manager = CreateManager(storage))
        {
            var existing = manager.Current;
            await existing.DispatchAsync(() => existing.Data.StartTurn(new UserChatMessage("initial", [])));
            metadata = existing.Data.Metadata;
            await manager.FlushPendingSavesAsync();

            var fileAttachment = new FileAttachment(new DirectLocaleKey("note.txt"), @"C:\temp\note.txt", "deadbeef", "text/plain");
            var first = existing.PendingInputs.Enqueue(
                new UserChatMessage("queued follow-up", [fileAttachment]),
                ChatInputDeliveryMode.Queue,
                null);
            firstPendingId = first.Id;
            existing.PendingInputs.Enqueue(
                new UserChatMessage("steer hint", []),
                ChatInputDeliveryMode.Steer,
                null);
            Dispatcher.UIThread.RunJobs();
            await manager.FlushPendingSavesAsync();
        }

        await using var restored = CreateManager(storage);
        await restored.InitializeAsync(CancellationToken.None);
        var reopened = await restored.LoadChatContextAsync(metadata) ?? throw new AssertionException("Missing saved chat.");
        // The queue is restored on the loader thread. Its tray projection arrives on the UI dispatcher.
        Assert.That(reopened.PendingInputs.WaitingCount, Is.EqualTo(2));
        Dispatcher.UIThread.RunJobs();
        await reopened.Presentation.PrepareInitialWindowAsync();
        Assert.Multiple(() =>
        {
            Assert.That(reopened.PendingInputs.IsDrainPaused, Is.True);
            Assert.That(reopened.PendingInputs.WaitingItems.Count, Is.EqualTo(2));
            Assert.That(reopened.PendingInputs.WaitingItems.All(item => item.IsPaused), Is.True);
            Assert.That(reopened.PendingInputs.QueuedItems.Single(), Is.SameAs(reopened.PendingInputs.WaitingItems[0]));
            Assert.That(reopened.PendingInputs.WaitingItems[0].Id, Is.EqualTo(firstPendingId));
            Assert.That(reopened.PendingInputs.WaitingItems[0].DeliveryMode, Is.EqualTo(ChatInputDeliveryMode.Queue));
            Assert.That(reopened.PendingInputs.WaitingItems[0].PreviewText, Is.EqualTo("queued follow-up"));
            Assert.That(
                reopened.PendingInputs.WaitingItems[0].Message.Attachments.OfType<FileAttachment>().Single().FilePath,
                Is.EqualTo(@"C:\temp\note.txt"));
            Assert.That(reopened.PendingInputs.WaitingItems[1].DeliveryMode, Is.EqualTo(ChatInputDeliveryMode.Steer));
            Assert.That(reopened.PendingInputs.WaitingItems[1].PreviewText, Is.EqualTo("steer hint"));
            var pending = reopened.Presentation.Rows.OfType<PendingSteerPresentationRow>().Single();
            Assert.That(pending.Item, Is.SameAs(reopened.PendingInputs.WaitingItems[1]));
            Assert.That(pending.Item.IsPaused, Is.True);
            Assert.That(reopened.Data.SelectedNodes.Count(node => node.Message is UserChatMessage), Is.EqualTo(1));
        });

        reopened.PendingInputs.ClearAllUserItems();
        Dispatcher.UIThread.RunJobs();
        await restored.FlushPendingSavesAsync();
        await using var db = files.Factory.CreateDbContext();
        Assert.That(await db.ChatInputs.CountAsync(), Is.Zero);
    }

    [AvaloniaTest]
    public void PendingInputCommands_WhenSteeringAndRequeuing_KeepOriginalOrderAndOnlyScrollOnPromotion()
    {
        using var manager = CreateManager(new TestChatContextStorage([]));
        using var lifetime = new System.Reactive.Disposables.CompositeDisposable();
        var composer = CreateComposer(manager, Substitute.For<IChatService>(), lifetime, Substitute.For<IStrategyEngine>());
        var queue = manager.Current.PendingInputs;
        var first = queue.Enqueue(new UserChatMessage("First", []), ChatInputDeliveryMode.Queue, null);
        var middle = queue.Enqueue(new UserChatMessage("Middle", []), ChatInputDeliveryMode.Queue, null);
        var last = queue.Enqueue(new UserChatMessage("Last", []), ChatInputDeliveryMode.Queue, null);
        var submissions = 0;
        composer.SteerSubmitted += (_, _) => submissions++;
        middle.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ChatPendingInputItem.DeliveryMode))
            {
                // The bubble captures the message synchronously when the mode changes.
                Assert.That(middle.Message.DeliveryMode, Is.EqualTo(middle.DeliveryMode));
            }
        };

        composer.SteerPendingInputCommand.Execute(middle);
        composer.SteerPendingInputCommand.Execute(middle);
        Assert.That(queue.QueuedItems, Is.EqualTo(new[] { first, last }));
        Assert.That(queue.WaitingItems, Is.EqualTo(new[] { first, middle, last }));
        Assert.That(queue.HasReadySteers, Is.True);

        composer.QueuePendingInputCommand.Execute(middle);
        composer.QueuePendingInputCommand.Execute(middle);
        Assert.That(queue.QueuedItems, Is.EqualTo(new[] { first, middle, last }));
        Assert.That(queue.HasReadySteers, Is.False);
        Assert.That(submissions, Is.EqualTo(1));
    }

    [AvaloniaTest]
    [TestCase(ChatInputDeliveryMode.Queue)]
    [TestCase(ChatInputDeliveryMode.Steer)]
    public async Task SendMessage_WhenReceiptFollowsPromotionOrRemoval_ScrollsOnlyWhenSteerAppears(ChatInputDeliveryMode mode)
    {
        using var manager = CreateManager(new TestChatContextStorage([]));
        using var lifetime = new System.Reactive.Disposables.CompositeDisposable();
        var service = Substitute.For<IChatService>();
        var queue = manager.Current.PendingInputs;
        var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.SubmitMessageAsync(manager.Current, Arg.Any<UserChatMessage>(), Arg.Any<CustomAssistant?>(), mode)
            .Returns(call =>
            {
                // ChatService exposes the pending input before the metadata update completes.
                queue.Enqueue(call.Arg<UserChatMessage>(), mode, call.Arg<CustomAssistant?>());
                return receipt.Task;
            });
        var composer = CreateComposer(manager, service, lifetime, Substitute.For<IStrategyEngine>());
        composer.Settings.ChatWindow.BusySubmissionMode = mode;
        var submissions = 0;
        composer.SteerSubmitted += (_, _) => submissions++;

        var sending = composer.SendMessageCommand.ExecuteAsync("Correction");
        var item = queue.WaitingItems.Single();
        Assert.That(submissions, Is.EqualTo(mode == ChatInputDeliveryMode.Steer ? 1 : 0));
        if (mode == ChatInputDeliveryMode.Queue)
        {
            composer.SteerPendingInputCommand.Execute(item);
        }
        else
        {
            Assert.That(queue.TryRemove(item.Id, out _), Is.True);
        }
        Assert.That(submissions, Is.EqualTo(1));

        receipt.SetResult(true);
        await sending;
        Assert.That(submissions, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public void ClearQueuedInputs_WithPausedAndFreshInputs_RemovesOnlyQueueAndPreservesSteerPause()
    {
        using var manager = CreateManager(new TestChatContextStorage([]));
        using var lifetime = new System.Reactive.Disposables.CompositeDisposable();
        var composer = CreateComposer(manager, Substitute.For<IChatService>(), lifetime, Substitute.For<IStrategyEngine>());
        var queue = manager.Current.PendingInputs;
        var pausedQueue = queue.Enqueue(new UserChatMessage("Later", []), ChatInputDeliveryMode.Queue, null);
        var pausedSteer = queue.Enqueue(new UserChatMessage("Correction", []), ChatInputDeliveryMode.Steer, null);
        queue.CancelDrain();
        var fresh = queue.Enqueue(new UserChatMessage("Change course", []), ChatInputDeliveryMode.Queue, null);
        queue.Enqueue(new UserChatMessage("Follow-up", []), ChatInputDeliveryMode.Queue, null);

        composer.SteerPendingInputCommand.Execute(pausedQueue);
        composer.SteerPendingInputCommand.Execute(fresh);
        Assert.That(pausedQueue.IsPaused && pausedQueue.IsQueue, Is.True);
        Assert.That(fresh.IsPaused, Is.False);
        Assert.That(queue.TakeForInjection().Steers.Single(), Is.SameAs(fresh));

        composer.ClearQueuedInputsCommand.Execute(null);
        Assert.That(queue.QueuedItems, Is.Empty);
        Assert.That(queue.WaitingItems, Is.EqualTo(new[] { pausedSteer, fresh }));
        Assert.That(queue.TryTakeSteer(fresh), Is.True);
        Assert.That(fresh.WasTakenForSteer, Is.True);
        Assert.That(queue.IsDrainPaused, Is.True);
        Assert.That(queue.TryTakeSteer(pausedSteer), Is.False);
        Assert.That(pausedSteer.WasTakenForSteer, Is.False);

        Assert.That(queue.ResumeDrain(), Is.True);
        Assert.That(pausedSteer.IsPaused, Is.False);
        Assert.That(queue.TryTakeSteer(pausedSteer), Is.True);
    }

    [AvaloniaTest]
    [TestCase(ChatInputDeliveryMode.Queue)]
    [TestCase(ChatInputDeliveryMode.Steer)]
    public async Task ComposerPrimaryAction_WhenIdleWithPausedInputOrInterruptedTurn_SwitchesBetweenResumeAndSend(ChatInputDeliveryMode mode)
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);
        await using var manager = CreateManager(storage);
        using var lifetime = new System.Reactive.Disposables.CompositeDisposable();
        var services = new ServiceCollection().BuildServiceProvider();
        lifetime.Add(services);
        var settings = new Settings(services);
        var visual = new ChatVisualService(new UnusedHostConnectionSource());
        lifetime.Add(visual);
        var realChatService = new ChatService(
            manager,
            Substitute.For<IChatPluginManager>(),
            Substitute.For<IModelSessionFactory>(),
            new AssistantSpecializationResolver(
                new AssistantCatalog(
                    Substitute.For<IPresetModelProvider>(),
                    Substitute.For<IOfficialModelProvider>(),
                    new Everywhere.Authentication.AuthenticationProviderRegistry()),
                settings),
            Substitute.For<IBlobStorage>(),
            settings,
            Substitute.For<IPromptService>(),
            Substitute.For<ISkillPromptProvider>(),
            new ModAttachmentRegistry(),
            new ChatToolRulesetRegistry(),
            Substitute.For<IStatisticsRecorder>(),
            visual,
            Substitute.For<IVisualContextScanEffect>(),
            services,
            NullLogger<ChatService>.Instance);

        var service = Substitute.For<IChatService>();
        service.CanResume(Arg.Any<ChatContext>()).Returns(call => realChatService.CanResume(call.ArgAt<ChatContext>(0)));
        var strategies = Substitute.For<IStrategyEngine>();
        var composer = CreateComposer(manager, service, lifetime, strategies);

        Assert.Multiple(() =>
        {
            Assert.That(composer.CanResumeConversation, Is.False);
            Assert.That(composer.PrimaryComposerMode, Is.EqualTo(ChatComposerPrimaryMode.Send));
            Assert.That(composer.IsPrimaryButtonEnabled, Is.False);
        });

        await using var completedContext = new RootChatContext(new ChatData(), null);
        completedContext.Data.StartTurn(new UserChatMessage("Done question", []));
        var completedAssistant = new AssistantChatMessage { IsBusy = false, FinishedAt = DateTimeOffset.UtcNow };
        completedAssistant.AddSpan(new AssistantChatMessageTextSpan("done") { FinishedAt = DateTimeOffset.UtcNow });
        completedContext.Data.Append(completedAssistant);
        Assert.That(realChatService.CanResume(completedContext), Is.False);

        await using var interruptedContext = new RootChatContext(new ChatData(), null);
        interruptedContext.Data.StartTurn(new UserChatMessage("Canceled question", []));
        interruptedContext.Data.Append(new AssistantChatMessage { IsCanceled = true });
        Assert.That(realChatService.CanResume(interruptedContext), Is.True);

        await using var unansweredContext = new RootChatContext(new ChatData(), null);
        unansweredContext.Data.StartTurn(new UserChatMessage("Unanswered question", []));
        Assert.That(realChatService.CanResume(unansweredContext), Is.True);

        manager.Current.PendingInputs.Restore(
            [new ChatPendingInputSnapshot(
                Guid.NewGuid(),
                new ChatInputDraftSnapshot("paused", [], null),
                mode,
                null,
                DateTimeOffset.UtcNow)],
            _ => null,
            pauseDrain: true);
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(composer.CanResumeConversation, Is.True);
            Assert.That(composer.PrimaryComposerMode, Is.EqualTo(ChatComposerPrimaryMode.Resume));
            Assert.That(composer.IsPrimaryButtonEnabled, Is.True);
        });

        composer.ChatInputAreaText = "typing new message";
        Assert.Multiple(() =>
        {
            Assert.That(composer.CanResumeConversation, Is.False);
            Assert.That(composer.PrimaryComposerMode, Is.EqualTo(ChatComposerPrimaryMode.Send));
            Assert.That(composer.CanSendDraft, Is.True);
        });

        composer.ChatInputAreaText = string.Empty;
        Assert.That(composer.CanResumeConversation, Is.True);
        Assert.That(composer.PrimaryComposerMode, Is.EqualTo(ChatComposerPrimaryMode.Resume));
        composer.PrimaryComposerActionCommand.Execute(null);
        service.Received(1).Resume(manager.Current);
    }

    [AvaloniaTest]
    public async Task PrimaryComposerMode_AndTurnInactiveCommands_TrackBusyAndSubmissionMode()
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);
        await using var manager = CreateManager(storage);
        using var lifetime = new System.Reactive.Disposables.CompositeDisposable();
        var service = Substitute.For<IChatService>();
        var strategies = Substitute.For<IStrategyEngine>();
        var composer = CreateComposer(manager, service, lifetime, strategies);

        manager.Current.Data.StartTurn(new UserChatMessage("hello", []));
        var assistant = new AssistantChatMessage { IsBusy = false, FinishedAt = DateTimeOffset.UtcNow };
        assistant.AddSpan(new AssistantChatMessageTextSpan("reply") { FinishedAt = DateTimeOffset.UtcNow });
        var assistantNode = manager.Current.Data.Append(assistant);

        Assert.Multiple(() =>
        {
            Assert.That(composer.PrimaryComposerMode, Is.EqualTo(ChatComposerPrimaryMode.Send));
            Assert.That(composer.IsNotBusy, Is.True);
            Assert.That(composer.RetryMessageNodeCommand.CanExecute(assistantNode), Is.True);
            Assert.That(composer.ContinueMessageNodeCommand.CanExecute(assistantNode), Is.True);
            Assert.That(composer.CompactContextCommand.CanExecute(null), Is.True);
        });

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.That(
            manager.Current.TryExecute(_ => release.Task, Substitute.For<IExceptionHandler>()),
            Is.True);
        Dispatcher.UIThread.RunJobs();

        composer.Settings.ChatWindow.BusySubmissionMode = ChatInputDeliveryMode.Queue;
        Assert.Multiple(() =>
        {
            Assert.That(composer.PrimaryComposerMode, Is.EqualTo(ChatComposerPrimaryMode.Queue));
            Assert.That(composer.IsNotBusy, Is.False);
            Assert.That(composer.RetryMessageNodeCommand.CanExecute(assistantNode), Is.False);
            Assert.That(composer.ContinueMessageNodeCommand.CanExecute(assistantNode), Is.False);
            Assert.That(composer.CompactContextCommand.CanExecute(null), Is.False);
        });

        composer.Settings.ChatWindow.BusySubmissionMode = ChatInputDeliveryMode.Steer;
        Assert.That(composer.PrimaryComposerMode, Is.EqualTo(ChatComposerPrimaryMode.Steer));

        release.SetResult();
    }

    [AvaloniaTheory]
    public async Task TakeScreenshot_WhenShortcutCapturesImage_AttachesToExpectedDraft(
        bool isWindowOpen,
        bool shouldAlwaysStartNewChat)
    {
        using var manager = CreateManager(new TestChatContextStorage([]));
        using var lifetime = new System.Reactive.Disposables.CompositeDisposable();
        var composer = CreateScreenshotComposer(manager, lifetime);
        composer.IsOpened = isWindowOpen;
        composer.Settings.ChatWindow.AlwaysStartNewChat = shouldAlwaysStartNewChat;
        var shouldStartNewChat = !isWindowOpen && shouldAlwaysStartNewChat;
        composer.PersistentState.MaxChatAttachmentCount = shouldStartNewChat ? 1 : 2;
        var previous = manager.Current;
        previous.Data.StartTurn(new UserChatMessage("Previous conversation", []));
        // The hidden conversation's attachment limit must not block a shortcut into a new draft.
        var earlierFile = new FileAttachment(new DirectLocaleKey("Earlier file"), "earlier.txt", "earlier", "text/plain");
        previous.Input.Draft.AttachmentsSource.Add(earlierFile);

        // Match the view's visibility update when the capture temporarily hides it.
        WeakReferenceMessenger.Default.Register<CloakChatWindowMessage>(
            composer, static (recipient, message) => ((ChatWindowViewModel)recipient).IsOpened = !message.IsCloaked);
        await composer.TakeScreenshotCommand.ExecuteAsync(null);

        Assert.Multiple(() =>
        {
            Assert.That(composer.IsOpened, Is.True);
            Assert.That(ReferenceEquals(manager.Current, previous), Is.EqualTo(!shouldStartNewChat));
            Assert.That(previous.Input.Draft.Attachments, Has.Count.EqualTo(shouldStartNewChat ? 1 : 2));
            Assert.That(previous.Input.Draft.Attachments[0], Is.SameAs(earlierFile));
            Assert.That(manager.Current.Input.Draft.Attachments.OfType<FileAttachment>().LastOrDefault()?.FilePath,
                Is.EqualTo("screenshot.png"));
        });
    }

    [AvaloniaTest]
    public async Task TakeScreenshot_WhenHistorySelectionIsLoading_PreservesSelectionAndOriginalDraft()
    {
        var target = Metadata("History", 1);
        var storage = new TestChatContextStorage([target]);
        var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.ContextLoader = async (_, token) =>
        {
            loadStarted.SetResult();
            await finishLoad.Task.WaitAsync(token);
            return Data(target, new UserChatMessage("Selected conversation", []));
        };
        await using var manager = CreateManager(storage);
        using var history = manager.BeginLoadSession();
        await history.LoadMoreAsync(10);
        using var lifetime = new System.Reactive.Disposables.CompositeDisposable();
        var importStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishImport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var composer = CreateScreenshotComposer(manager, lifetime, () =>
        {
            importStarted.SetResult();
            return finishImport.Task;
        });
        composer.Settings.ChatWindow.AlwaysStartNewChat = true;
        var previous = manager.Current;
        previous.Data.StartTurn(new UserChatMessage("Previous conversation", []));
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ChatContextManager.Current) && manager.Current.Data.Metadata.Id == target.Id)
                published.TrySetResult();
        };

        var capture = composer.TakeScreenshotCommand.ExecuteAsync(null);
        try
        {
            await importStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            manager.CurrentMetadata = target;
            await loadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(manager.Current, Is.SameAs(previous));

            finishImport.SetResult();
            await capture.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(manager.Current, Is.SameAs(previous));
            Assert.That(previous.Input.Draft.Attachments.OfType<FileAttachment>().Single().FilePath, Is.EqualTo("screenshot.png"));

            finishLoad.SetResult();
            await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(manager.Current.Input.Draft.Attachments, Is.Empty);
        }
        finally
        {
            finishImport.TrySetResult();
            finishLoad.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task TakeScreenshot_WhenReusingFullDraft_ShowsAttachmentLimitWarning()
    {
        using var manager = CreateManager(new TestChatContextStorage([]));
        using var lifetime = new System.Reactive.Disposables.CompositeDisposable();
        var composer = CreateScreenshotComposer(manager, lifetime);
        composer.Settings.ChatWindow.AlwaysStartNewChat = true;
        composer.PersistentState.MaxChatAttachmentCount = 1;
        var retainedDraft = manager.Current;
        var earlierFile = new FileAttachment(new DirectLocaleKey("Earlier file"), "earlier.txt", "earlier", "text/plain");
        retainedDraft.Input.Draft.AttachmentsSource.Add(earlierFile);
        var previous = manager.CreateChat(isTemporary: false);
        previous.Data.StartTurn(new UserChatMessage("Previous conversation", []));

        var resources = (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://ShadUI/Controls/Resources.axaml"));
        var theme = resources["ToastHostTheme"] as ControlTheme ?? throw new AssertionException("No toast host theme.");
        var toastHost = new ToastHost { Theme = theme };
        var window = new Window { Width = 600, Height = 220, Content = toastHost };
        window.Resources.MergedDictionaries.Add(resources);
        try
        {
            window.Show();
            window.UpdateLayout();
            Assert.That(ToastManager.ResolveHost(window), Is.SameAs(toastHost));
            await composer.TakeScreenshotCommand.ExecuteAsync(null);
            await PumpDispatcherAsync();
            window.UpdateLayout();

            Assert.Multiple(() =>
            {
                Assert.That(manager.Current, Is.SameAs(retainedDraft));
                Assert.That(retainedDraft.Input.Draft.Attachments, Is.EqualTo(new[] { earlierFile }));
                Assert.That(previous.Input.Draft.Attachments, Is.Empty);
                var toasts = window.GetVisualDescendants().OfType<ItemsControl>().SelectMany(corner => corner.Items.OfType<Toast>());
                Assert.That(toasts.Select(toast => toast.Title), Is.EqualTo(new[] { LocaleKey.ChatWindow_AttachmentLimitReached.I18N() }));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task TakeScreenshot_WhenShortcutCaptureIsCanceled_KeepsCurrentChat()
    {
        using var manager = CreateManager(new TestChatContextStorage([]));
        using var lifetime = new System.Reactive.Disposables.CompositeDisposable();
        var screenSelection = Substitute.For<IScreenSelectionService>();
        screenSelection.TakeScreenshotAsync(Arg.Any<IHostedVisualContext>(), null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Bitmap?>(null));
        var composer = CreateComposer(manager, Substitute.For<IChatService>(), lifetime,
            Substitute.For<IStrategyEngine>(), screenSelection);
        composer.Settings.ChatWindow.AlwaysStartNewChat = true;
        var previous = manager.Current;
        previous.Data.StartTurn(new UserChatMessage("Previous conversation", []));

        await composer.TakeScreenshotCommand.ExecuteAsync(null);

        Assert.That(manager.Current, Is.SameAs(previous));
    }

    // Protects the unified capture host contract: screenshots run through IChatWindowCaptureHost
    // so temporary cloaking never goes through CloakChatWindowMessage or mutates explicit visibility versions.
    [AvaloniaTheory]
    public async Task TakeScreenshot_WithCaptureHost_UsesHostTemporaryCloakWithoutSendingCloakMessages(bool isWindowVisible)
    {
        using var manager = CreateManager(new TestChatContextStorage([]));
        using var lifetime = new System.Reactive.Disposables.CompositeDisposable();
        var composer = CreateScreenshotComposer(manager, lifetime);
        composer.Settings.ChatWindow.AlwaysStartNewChat = true;
        var host = new FakeCaptureHost { IsEffectiveVisible = isWindowVisible };
        composer.CaptureHost = host;
        var previous = manager.Current;
        previous.Data.StartTurn(new UserChatMessage("Previous conversation", []));

        var cloakMessages = new List<bool>();
        WeakReferenceMessenger.Default.Register<CloakChatWindowMessage>(
            cloakMessages, static (recipient, message) => ((List<bool>)recipient).Add(message.IsCloaked));
        try
        {
            await composer.TakeScreenshotCommand.ExecuteAsync(null);
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<CloakChatWindowMessage>(cloakMessages);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cloakMessages, Is.Empty);
            Assert.That(host.ExclusiveRuns, Is.EqualTo(1));
            Assert.That(host.TemporaryCloakCount, Is.EqualTo(isWindowVisible ? 1 : 0));
            Assert.That(host.RevealOrRestoreCount, Is.EqualTo(1));
            Assert.That(host.IsEffectiveVisible, Is.True);
            Assert.That(ReferenceEquals(manager.Current, previous), Is.EqualTo(isWindowVisible));
            Assert.That(manager.Current.Input.Draft.Attachments.OfType<FileAttachment>().Single().FilePath, Is.EqualTo("screenshot.png"));
        }
    }

    // Protects the shared deferred-capture rules (used by both PickVisualElement and TakeScreenshot):
    // a full hidden chat must not block starting a new chat, whereas a pending history switch blocks CreateNew.
    [AvaloniaTest]
    public async Task DeferredCapture_WhenStartsFromHiddenFullChat_StartsNewChatAndRespectsNavigationGuard()
    {
        var target = Metadata("History", 1);
        var storage = new TestChatContextStorage([target]);
        var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.ContextLoader = async (_, token) =>
        {
            loadStarted.SetResult();
            await finishLoad.Task.WaitAsync(token);
            return Data(target, new UserChatMessage("Selected conversation", []));
        };
        await using var manager = CreateManager(storage);
        using var history = manager.BeginLoadSession();
        await history.LoadMoreAsync(10);
        using var lifetime = new System.Reactive.Disposables.CompositeDisposable();
        var composer = CreateComposer(manager, Substitute.For<IChatService>(), lifetime, Substitute.For<IStrategyEngine>());
        composer.Settings.ChatWindow.AlwaysStartNewChat = true;
        composer.PersistentState.MaxChatAttachmentCount = 1;

        var previous = manager.Current;
        previous.Data.StartTurn(new UserChatMessage("Previous conversation", []));
        previous.Input.Draft.AttachmentsSource.Add(
            new FileAttachment(new DirectLocaleKey("Earlier"), "earlier.txt", "earlier", "text/plain"));

        var activation = composer.BeginDeferredCapture(isWindowVisible: false);
        Assert.That(composer.IsCaptureBlockedByAttachmentLimit(activation), Is.False);

        var (destination, draft) = composer.ResolveDeferredCaptureDestination(activation);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(destination, Is.Not.SameAs(previous));
            Assert.That(manager.Current, Is.SameAs(destination));
            Assert.That(draft.Attachments, Is.Empty);
        }

        // While a history switch is pending, deferred capture must keep the original draft instead of canceling the switch.
        var switchOrigin = manager.Current;
        var guarded = composer.BeginDeferredCapture(isWindowVisible: false);
        manager.CurrentMetadata = target;
        try
        {
            await loadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var (preservedDestination, preservedDraft) = composer.ResolveDeferredCaptureDestination(guarded);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(preservedDestination, Is.SameAs(switchOrigin));
                Assert.That(preservedDraft, Is.SameAs(switchOrigin.Input.ActiveDraft));
            }
        }
        finally
        {
            finishLoad.TrySetResult();
        }
    }

    // Protects the IChatContextManager navigation guard against direct state changes and ABA draft reuse.
    [AvaloniaTest]
    public async Task ChatNavigationSnapshot_WhenCurrentChangesOrSwitchPending_RejectsTryCreateNew()
    {
        var target = Metadata("History", 1);
        var storage = new TestChatContextStorage([target]);
        var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.ContextLoader = async (_, token) =>
        {
            loadStarted.SetResult();
            await finishLoad.Task.WaitAsync(token);
            return Data(target, new UserChatMessage("Selected conversation", []));
        };
        await using var manager = CreateManager(storage);
        using var history = manager.BeginLoadSession();
        await history.LoadMoreAsync(10);

        var first = manager.Current;
        first.Data.StartTurn(new UserChatMessage("Turn 1", []));

        var snapshotBeforeChat = manager.CaptureNavigationSnapshot();
        var second = manager.CreateChat(isTemporary: false);
        second.Data.StartTurn(new UserChatMessage("Turn 2", []));
        Assert.That(manager.TryCreateNewIfUnchanged(snapshotBeforeChat), Is.False);

        var snapshotBeforeSwitch = manager.CaptureNavigationSnapshot();
        manager.CurrentMetadata = target;
        try
        {
            await loadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var snapshotWhileSwitching = manager.CaptureNavigationSnapshot();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(snapshotWhileSwitching.WasSwitching, Is.True);
                Assert.That(manager.TryCreateNewIfUnchanged(snapshotBeforeSwitch), Is.False);
                Assert.That(manager.TryCreateNewIfUnchanged(snapshotWhileSwitching), Is.False);
            }
        }
        finally
        {
            finishLoad.TrySetResult();
        }
    }

    private static ChatWindowViewModel CreateScreenshotComposer(
        ChatContextManager manager,
        System.Reactive.Disposables.CompositeDisposable lifetime,
        Func<Task>? beforeImportCompletes = null)
    {
        var screenSelection = Substitute.For<IScreenSelectionService>();
        screenSelection.TakeScreenshotAsync(Arg.Any<IHostedVisualContext>(), null, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Bitmap?>(
                new WriteableBitmap(new PixelSize(1, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul)));
        var blobStorage = Substitute.For<IBlobStorage>();
        blobStorage.StorageBlobAsync(Arg.Any<Stream>(), "image/png", null, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (beforeImportCompletes is not null) await beforeImportCompletes();
                return new BlobEntity
                {
                    Sha256 = "screenshot",
                    LocalPath = "screenshot.png",
                    MimeType = "image/png",
                    Size = 0,
                    CreatedAt = DateTimeOffset.UtcNow,
                };
            });
        return CreateComposer(manager, Substitute.For<IChatService>(), lifetime,
            Substitute.For<IStrategyEngine>(), screenSelection, blobStorage);
    }

    internal static ChatWindowViewModel CreateComposer(
        ChatContextManager manager,
        IChatService service,
        System.Reactive.Disposables.CompositeDisposable lifetime,
        IStrategyEngine strategies,
        IScreenSelectionService? screenSelection = null,
        IBlobStorage? blobStorage = null,
        Settings? settings = null)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        lifetime.Add(services);
        settings ??= new Settings(services);
        settings.TextSelection.ShouldStartToolbarChatsAsTemporary = false;
        strategies.Registry.Returns(new StrategyRegistry([]));
        var actions = new TextSelectionToolbarActionsManager(settings, strategies);
        lifetime.Add(actions);
        var catalog = new AssistantCatalog(
            Substitute.For<IPresetModelProvider>(),
            Substitute.For<IOfficialModelProvider>(),
            new Everywhere.Authentication.AuthenticationProviderRegistry());
        var resolver = new AssistantSpecializationResolver(catalog, settings);
        var toolbar = new TextSelectionToolbarService(services, settings, resolver, Substitute.For<IOverlayInputWatcher>(),
            Substitute.For<IWindowHelper>(), actions, NullLogger<TextSelectionToolbarService>.Instance);
        lifetime.Add(toolbar);
        var visual = new ChatVisualService(new UnusedHostConnectionSource());
        lifetime.Add(visual);
        var composer = new ChatWindowViewModel(settings, new PersistentState(new InMemoryKeyValueStorage()), manager,
            Substitute.For<ISoftwareUpdater>(), service, screenSelection ?? Substitute.For<IScreenSelectionService>(),
            blobStorage ?? Substitute.For<IBlobStorage>(),
            strategies, Substitute.For<Everywhere.Chat.Plugins.IChatPluginManager>(), visual, toolbar, NullLogger<ChatWindowViewModel>.Instance);
        lifetime.Add(composer);
        return composer;
    }

    private sealed class FakeCaptureHost : IChatWindowCaptureHost
    {
        public bool IsEffectiveVisible { get; set; }

        public int ExclusiveRuns { get; private set; }

        public int TemporaryCloakCount { get; private set; }

        public int RevealOrRestoreCount { get; private set; }

        public Task CaptureVisualElementAsync(VisualElementCaptureRequest request, CancellationToken cancellationToken)
        {
            throw new AssertionException("Screenshot test should invoke RunExclusiveCaptureAsync rather than visual element capture.");
        }

        public async Task RunExclusiveCaptureAsync(
            Func<ChatCaptureWindowSession, CancellationToken, Task> operation,
            CancellationToken cancellationToken)
        {
            ExclusiveRuns++;
            var session = new ChatCaptureWindowSession(
                IsEffectiveVisible,
                () =>
                {
                    TemporaryCloakCount++;
                    IsEffectiveVisible = false;
                },
                () =>
                {
                    RevealOrRestoreCount++;
                    IsEffectiveVisible = true;
                });

            try
            {
                await operation(session, cancellationToken);
            }
            finally
            {
                session.RestoreAfterSessionIfNeeded();
            }
        }
    }

    private sealed class UnusedHostConnectionSource : IHostConnectionSource
    {
        public ValueTask<RpcConnection> GetConnectionAsync(ProcessRole role, CancellationToken cancellationToken = default)
        {
            throw new AssertionException("Text-only composer operations must not require a native host.");
        }

        public IAsyncEnumerable<RpcConnection> WatchConnectionsAsync(ProcessRole role, CancellationToken cancellationToken = default)
        {
            throw new AssertionException("Text-only composer operations must not require a native host.");
        }
    }
}
