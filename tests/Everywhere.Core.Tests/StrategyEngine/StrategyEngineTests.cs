using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Everywhere.Chat;
using Everywhere.I18N;
using Everywhere.StrategyEngine;
using Everywhere.StrategyEngine.BuiltIn;
using Everywhere.Views;
using Microsoft.Extensions.Logging.Abstractions;

namespace Everywhere.Core.Tests.StrategyEngine;

public sealed class StrategyEngineTests
{
    [Test]
    public void StrategyRegistry_RegisterProviderAndHook_NotifiesChangedAndDisposesCleanly()
    {
        var registry = new StrategyRegistry([]);
        var changedCount = 0;
        registry.Changed += (_, _) => changedCount++;

        var provider = new TestProvider("test", "sample", "alpha");
        var hook = new TestHook(StrategyHookPriority.Default, shouldInvokeWhenHandled: false, _ => { });

        var providerRegistration = registry.RegisterProvider(provider);
        var hookRegistration = registry.RegisterHook(hook);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changedCount, Is.EqualTo(2));
            Assert.That(registry.GetRegisteredStrategies().Select(static s => s.Id), Is.EqualTo(["test.alpha"]));
            Assert.That(registry.GetRegisteredHooks(), Is.EqualTo([hook]));
        }

        providerRegistration.Dispose();
        providerRegistration.Dispose();
        hookRegistration.Dispose();
        hookRegistration.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changedCount, Is.EqualTo(4));
            Assert.That(registry.GetRegisteredStrategies(), Is.Empty);
            Assert.That(registry.GetRegisteredHooks(), Is.Empty);
        }
    }

    [Test]
    public void StrategyRegistry_DualProviderAndHook_RegistersAndUnregistersAtomicallyWithoutDuplicates()
    {
        var registry = new StrategyRegistry([]);
        var dual = new DualProviderAndHook();

        var providerHandle = registry.RegisterProvider(dual);
        var extraHookHandle = registry.RegisterHook(dual);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.GetRegisteredStrategies().Select(static s => s.Id), Is.EqualTo(["mod.dual-action"]));
            Assert.That(registry.GetRegisteredHooks().Count(), Is.EqualTo(1));
        }

        extraHookHandle.Dispose();
        Assert.That(registry.GetRegisteredHooks().Count(), Is.EqualTo(1));

        providerHandle.Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.GetRegisteredStrategies(), Is.Empty);
            Assert.That(registry.GetRegisteredHooks(), Is.Empty);
        }
    }

    [Test]
    public async Task StrategyEngine_ActivateAsync_RespectsPriorityIsHandledObserverAndIsolatesExceptions()
    {
        var invocations = new List<string>();
        var registry = new StrategyRegistry(
            [],
            [
                new TestHook(
                    StrategyHookPriority.Observe,
                    shouldInvokeWhenHandled: true,
                    context => invocations.Add($"observe:{context.IsHandled}")),
                new TestHook(
                    StrategyHookPriority.Default,
                    shouldInvokeWhenHandled: false,
                    _ => invocations.Add("skipped")),
                new TestHook(
                    StrategyHookPriority.Intercept,
                    shouldInvokeWhenHandled: false,
                    context =>
                    {
                        invocations.Add("intercept");
                        context.IsHandled = true;
                    }),
                new TestHook(
                    StrategyHookPriority.Intercept + 10,
                    shouldInvokeWhenHandled: false,
                    _ =>
                    {
                        invocations.Add("fault");
                        throw new InvalidOperationException("boom");
                    }),
                new TestHook(
                    StrategyHookPriority.Intercept,
                    shouldInvokeWhenHandled: false,
                    _ => invocations.Add("intercept-second"))
            ]);

        var engine = new Everywhere.StrategyEngine.StrategyEngine(registry, NullLogger<Everywhere.StrategyEngine.StrategyEngine>.Instance);
        var context = new RecordingActivationContext();
        var strategy = CreateStrategy("builtin.sample");

        await engine.ActivateAsync(strategy, context);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.IsHandled, Is.True);
            Assert.That(invocations, Is.EqualTo(["fault", "intercept", "observe:True"]));
        }

        invocations.Clear();
        var equalPriorityRegistry = new StrategyRegistry(
            [],
            [
                new TestHook(StrategyHookPriority.Default, shouldInvokeWhenHandled: false, _ => invocations.Add("first")),
                new TestHook(StrategyHookPriority.Default, shouldInvokeWhenHandled: false, _ => invocations.Add("second")),
                new TestHook(StrategyHookPriority.Default, shouldInvokeWhenHandled: false, _ => invocations.Add("third"))
            ]);
        var equalPriorityEngine = new Everywhere.StrategyEngine.StrategyEngine(
            equalPriorityRegistry,
            NullLogger<Everywhere.StrategyEngine.StrategyEngine>.Instance);
        await equalPriorityEngine.ActivateAsync(strategy, new RecordingActivationContext());
        Assert.That(invocations, Is.EqualTo(["first", "second", "third"]));
    }

    [Test]
    public void GlobalAndEmptyStateProviders_EvaluateAttachmentAndPluginConditions_ReturnExpectedStarters()
    {
        var registry = new StrategyRegistry([new GlobalStrategyProvider(), new EmptyStateStrategyProvider()]);
        var engine = new Everywhere.StrategyEngine.StrategyEngine(registry, NullLogger<Everywhere.StrategyEngine.StrategyEngine>.Instance);

        var blankAllDisabled = engine.GetStrategies(StrategyContext.FromAttachments([], new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
        var blankWebAndFiles = engine.GetStrategies(
            StrategyContext.FromAttachments(
                [],
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "builtin.web", "builtin.file_system" }));
        var withAttachment = engine.GetStrategies(
            StrategyContext.FromAttachments(
                [new TextAttachment(new DirectLocaleKey("note"), "hello")],
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "builtin.web", "builtin.file_system" }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                blankAllDisabled.Select(static s => s.Id),
                Is.EqualTo(["builtin.create-mod", EmptyStateStrategyProvider.PickVisualElementStrategyId]));
            Assert.That(
                blankWebAndFiles.Select(static s => s.Id),
                Is.EqualTo(["builtin.create-mod", "builtin.web-research", "builtin.local-files", EmptyStateStrategyProvider.PickVisualElementStrategyId]));
            Assert.That(
                withAttachment.Select(static s => s.Id),
                Is.EqualTo(["builtin.help", "builtin.summarize", "builtin.what-is-this"]));
        }
    }

    [Test]
    public async Task EmptyStateStrategyProvider_OnActivatePickVisualElement_InvokesPickAndMarksHandled()
    {
        var provider = new EmptyStateStrategyProvider();
        var registry = new StrategyRegistry([provider]);
        var engine = new Everywhere.StrategyEngine.StrategyEngine(registry, NullLogger<Everywhere.StrategyEngine.StrategyEngine>.Instance);

        var pickContext = new RecordingActivationContext();
        await engine.ActivateAsync(CreateStrategy(EmptyStateStrategyProvider.PickVisualElementStrategyId), pickContext);

        var otherContext = new RecordingActivationContext();
        await engine.ActivateAsync(CreateStrategy("builtin.web-research"), otherContext);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pickContext.IsHandled, Is.True);
            Assert.That(pickContext.PickVisualElementCallCount, Is.EqualTo(1));
            Assert.That(otherContext.IsHandled, Is.False);
            Assert.That(otherContext.PickVisualElementCallCount, Is.Zero);
        }
    }

    [AvaloniaTest]
    public void ChatEmptyStateView_ResizeAcrossBreakpoints_UpdatesLayoutStateWithoutMotionErrors()
    {
        var view = new ChatEmptyStateView
        {
            Strategies =
            [
                CreateStrategy("mod.create-mod"),
                CreateStrategy("builtin.web-research"),
                CreateStrategy("builtin.local-files"),
                CreateStrategy(EmptyStateStrategyProvider.PickVisualElementStrategyId)
            ]
        };

        var window = new Window
        {
            Width = 380,
            Height = 280,
            Content = view
        };

        window.Show();
        try
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(view.LayoutState, Is.EqualTo("compact"));
                Assert.That(view.StrategyColumns, Is.EqualTo(1));
                Assert.That(view.SubtitleKey, Is.Not.Null);
            }

            window.Width = 620;
            window.Height = 340;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(view.LayoutState, Is.EqualTo("wide"));
                Assert.That(view.StrategyColumns, Is.EqualTo(2));
            }

            window.Width = 900;
            window.Height = 700;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(view.LayoutState, Is.EqualTo("spacious"));
                Assert.That(view.StrategyColumns, Is.EqualTo(2));
            }

            window.Width = 380;
            window.Height = 280;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(view.LayoutState, Is.EqualTo("compact"));
                Assert.That(view.StrategyColumns, Is.EqualTo(1));
                Assert.That(view.SubtitleKey, Is.Not.Null);
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static Strategy CreateStrategy(string id) => new()
    {
        Id = id,
        NameKey = new DirectLocaleKey(id)
    };

    private sealed class TestProvider(string @namespace, string id, string strategyId) : IStrategyProvider
    {
        public string Id => id;

        public string Namespace => @namespace;

        public IEnumerable<Strategy> GetStrategies() => [CreateStrategy(strategyId)];
    }

    private sealed class DualProviderAndHook : IStrategyProvider, IStrategyHook
    {
        public string Id => "dual";

        public string Namespace => "mod";

        public IEnumerable<Strategy> GetStrategies() => [CreateStrategy("dual-action")];
    }

    private sealed class TestHook(int priority, bool shouldInvokeWhenHandled, Action<IStrategyActivationContext> action) : IStrategyHook
    {
        public int Priority => priority;

        public bool ShouldInvokeWhenHandled => shouldInvokeWhenHandled;

        public ValueTask OnActivateAsync(
            Strategy strategy,
            IStrategyActivationContext context,
            CancellationToken cancellationToken = default)
        {
            action(context);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingActivationContext : IStrategyActivationContext
    {
        public bool IsHandled { get; set; }

        public int PickVisualElementCallCount { get; private set; }

        public Task PickVisualElementAsync(CancellationToken cancellationToken = default)
        {
            PickVisualElementCallCount++;
            return Task.CompletedTask;
        }

        public Task TakeScreenshotAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void SelectStrategy(Strategy? strategy) { }

        public void SetInputText(string? text) { }

        public void FocusInput() { }

        public Task SubmitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
