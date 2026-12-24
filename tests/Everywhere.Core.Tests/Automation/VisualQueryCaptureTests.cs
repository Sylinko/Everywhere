using Avalonia;
using Avalonia.Platform;
using Everywhere.Automation;
using Everywhere.Configuration;
using Everywhere.Interop;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Everywhere.Core.Tests.Automation;

/// <summary>Verifies query-to-image ownership without initializing a desktop renderer.</summary>
public sealed class VisualQueryCaptureTests
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task BuildAsync_WhenCaptureDeliveryIsOptional_PreservesPublicationAndOwnership(bool hasReceiver, bool shouldReject)
    {
        using var context = new VisualContext();
        using var retention = context.CreateRetention();
        using var turn = context.BeginTurn();
        var capture = new TestCapture();
        var element = context.GetIdentityMap<string>(StringComparer.Ordinal).GetOrAdd(retention, "window", capture, static (identity, value) => new CaptureElement(identity, value));
        var received = new List<IVisualElementCapture>();
        Action<IVisualElementCapture>? receiver = hasReceiver ? image =>
        {
            if (shouldReject) throw new InvalidOperationException("Delivery failed before ownership transfer.");
            received.Add(image);
        } : null;
        var query = new VisualQuery(context, receiver is null ? null : (capture, _) =>
        {
            receiver(capture);
            return ValueTask.CompletedTask;
        });
        var result = await query.BuildAsync(
            [element, element],
            new VisualQueryRequest { Directions = VisualContextTraverseDirections.Origin },
            VisualContextPromptOptions.Default);
        Assert.Multiple(() =>
        {
            Assert.That(element.CaptureCount, Is.EqualTo(hasReceiver ? 1 : 0));
            Assert.That(result.RepresentedTargetCount, Is.EqualTo(1));
            Assert.That(result.Content, Does.Contain("TopLevel"));
            Assert.That(result.Content, Does.Not.Contain("box="));
            Assert.That(capture.DisposeCount, Is.EqualTo(shouldReject ? 1 : 0));
        });
        context.Dispose();
        foreach (var image in received)
        {
            Assert.That(capture.DisposeCount, Is.Zero);
            image.Dispose();
        }
    }

    [Test]
    public async Task BuildAsync_WhenCanceledAfterCapture_DisposesUndeliveredImageWithoutPublishing()
    {
        using var context = new VisualContext();
        using var retention = context.CreateRetention();
        using var turn = context.BeginTurn();
        using var cancellation = new CancellationTokenSource();
        var capture = new TestCapture();
        var element = context.GetIdentityMap<string>(StringComparer.Ordinal).GetOrAdd(retention, "window", (Capture: capture, Cancellation: cancellation), static (identity, state) => new CaptureElement(identity, state.Capture, state.Cancellation));
        var query = new VisualQuery(context, (_, _) =>
        {
            Assert.Fail("Canceled capture must not be delivered.");
            return ValueTask.CompletedTask;
        });
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await query.BuildAsync(
            [element],
            new VisualQueryRequest { Directions = VisualContextTraverseDirections.Origin },
            VisualContextPromptOptions.Default,
            cancellation.Token));
        Assert.Multiple(() =>
        {
            Assert.That(capture.DisposeCount, Is.EqualTo(1));
            Assert.That(context.TargetCount, Is.Zero);
        });
    }

    [Test]
    public void ScanScope_WhenCanceled_RejectsAndDisposesCapture()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var settings = new Settings(new ServiceCollection().BuildServiceProvider());
        var effect = new VisualElementEffect(Substitute.For<IWindowHelper>(), settings, NullLogger<VisualElementEffect>.Instance);
        using var canceledScope = effect.Begin(cancellation.Token);
        var rejected = new TestCapture();
        canceledScope.AddCapture(rejected);
        Assert.That(rejected.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public void ScanScope_WhenVisualContextAnimationDisabled_DisposesCaptureWithoutScanning()
    {
        var settings = new Settings(new ServiceCollection().BuildServiceProvider());
        settings.ChatWindow.EnableVisualContextAnimation = false;
        var effect = new VisualElementEffect(Substitute.For<IWindowHelper>(), settings, NullLogger<VisualElementEffect>.Instance);
        using var scope = effect.Begin(CancellationToken.None);
        var capture = new TestCapture();
        scope.AddCapture(capture);
        scope.Complete();
        Assert.That(capture.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public void ScanScope_WhenReducedMotionEnabled_OverridesRuntimeWithoutMutatingSetting()
    {
        var previous = ShadUI.MotionAssist.IsReducedMotion;
        try
        {
            ShadUI.MotionAssist.IsReducedMotion = true;
            var settings = new Settings(new ServiceCollection().BuildServiceProvider());
            var effect = new VisualElementEffect(Substitute.For<IWindowHelper>(), settings, NullLogger<VisualElementEffect>.Instance);
            using var scope = effect.Begin(CancellationToken.None);
            var capture = new TestCapture();
            scope.AddCapture(capture);
            scope.Complete();

            Assert.Multiple(() =>
            {
                Assert.That(capture.DisposeCount, Is.EqualTo(1));
                Assert.That(settings.ChatWindow.EnableVisualContextAnimation, Is.True);
            });
        }
        finally
        {
            ShadUI.MotionAssist.IsReducedMotion = previous;
        }
    }

    [Test]
    public void Image_WhenSharedByScreens_DisposesOnlyAfterLastReference()
    {
        var resource = new TestCapture();
        var image = new VisualEffectImage<TestCapture>(resource);
        image.AddRef();
        image.AddRef();
        image.Dispose();
        image.Dispose();
        Assert.That(resource.DisposeCount, Is.Zero);
        image.Dispose();
        Assert.That(resource.DisposeCount, Is.EqualTo(1));
    }

    private sealed class CaptureElement(VisualElementIdentity identity, TestCapture capture, CancellationTokenSource? cancellation = null) : VisualElement(identity, "window")
    {
        public int CaptureCount { get; private set; }
        protected override VisualElementQueryResult QueryCore(VisualElementQueryRequest request) => new(this,
            new VisualElementSnapshot(Id, VisualElementType.TopLevel, VisualElementStates.None, "Window", null, false, new PixelRect(0, 0, 100, 100), null, null), VisualElementFields.All, VisualElementFields.None, null);
        protected override VisualElementTextReadResult ReadTextCore(int offset, int maxCharacters, int maximumProbeCharacters) => new(string.Empty, null, null);
        protected override IVisualElementCursor CreateEnumeratorCore(
            VisualElementRelation relation,
            VisualElementQueryRequest request,
            int offset,
            CancellationToken cancellationToken) =>
            Substitute.For<IVisualElementCursor>();
        protected override Task<IVisualElementCapture> CaptureCoreAsync(CancellationToken cancellationToken)
        {
            CaptureCount++;
            cancellation?.Cancel();
            return Task.FromResult<IVisualElementCapture>(capture);
        }
        protected override void ReleaseCore() { }
    }

    private sealed class TestCapture : IVisualElementCapture
    {
        public PixelRect Bounds => new(-10, 20, 100, 100);
        public PixelSize Size => new(10, 10);
        public PixelFormat Format => PixelFormat.Bgra8888;
        public AlphaFormat AlphaFormat => AlphaFormat.Opaque;
        public nint Data => 0;
        public int Stride => 40;
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }
}
