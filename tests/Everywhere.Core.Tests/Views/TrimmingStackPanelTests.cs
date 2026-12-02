using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Everywhere.Views;

namespace Everywhere.Core.Tests.Views;

[TestFixture]
public sealed class TrimmingStackPanelTests
{
    [AvaloniaTest]
    public void OverflowChild_WhenSpaceIsExhausted_IsHiddenWithoutMutatingIsVisible()
    {
        var first = CreateChild(80);
        var second = CreateChild(80);
        var third = CreateChild(80);
        var panel = new TrimmingStackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            MinimumLeadingVisibleItems = 1,
            Children = { first, second, third }
        };

        var window = ShowPanel(panel, width: 170);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(panel.DesiredSize.Width, Is.EqualTo(170).Within(0.001));
                Assert.That(first.Bounds.X, Is.EqualTo(0).Within(0.001));
                Assert.That(first.Bounds.Width, Is.EqualTo(80).Within(0.001));
                Assert.That(second.Bounds.X, Is.EqualTo(90).Within(0.001));
                Assert.That(second.Bounds.Width, Is.EqualTo(80).Within(0.001));

                Assert.That(third.IsVisible, Is.True);
                Assert.That(third.Opacity, Is.EqualTo(0d));
                Assert.That(third.ClipToBounds, Is.True);
                Assert.That(third.IsHitTestVisible, Is.False);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void OverflowChild_WhenAvailableWidthExpands_RestoresLocalOpacityClipAndHitTesting()
    {
        var first = CreateChild(80);
        var second = CreateChild(80);
        var third = new Border
        {
            Width = 80,
            Height = 20,
            Opacity = 0.75,
            ClipToBounds = false,
            IsHitTestVisible = true
        };
        var panel = new TrimmingStackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            MinimumLeadingVisibleItems = 1,
            Children = { first, second, third }
        };

        var window = ShowPanel(panel, width: 170);
        try
        {
            Assert.That(panel.DesiredSize.Width, Is.EqualTo(170).Within(0.001));
            Assert.That(third.Opacity, Is.EqualTo(0d));

            panel.Width = 260;
            window.UpdateLayout();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(third.Bounds.X, Is.EqualTo(180).Within(0.001));
                Assert.That(third.Bounds.Width, Is.EqualTo(80).Within(0.001));
                Assert.That(third.Opacity, Is.EqualTo(0.75).Within(0.001));
                Assert.That(third.ClipToBounds, Is.False);
                Assert.That(third.IsHitTestVisible, Is.True);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void OverflowChild_WhenRemovedFromChildren_RestoresOverriddenProperties()
    {
        var first = CreateChild(80);
        var second = new Border
        {
            Width = 80,
            Height = 20,
            Opacity = 0.8,
            ClipToBounds = false,
            IsHitTestVisible = true
        };
        var panel = new TrimmingStackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            MinimumLeadingVisibleItems = 1,
            Children = { first, second }
        };

        var window = ShowPanel(panel, width: 100);
        try
        {
            Assert.That(first.Bounds.Width, Is.EqualTo(80).Within(0.001));
            Assert.That(second.Opacity, Is.Zero);
            Assert.That(second.ClipToBounds, Is.True);
            Assert.That(second.IsHitTestVisible, Is.False);

            panel.Children.Remove(second);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(second.Opacity, Is.EqualTo(0.8).Within(0.001));
                Assert.That(second.ClipToBounds, Is.False);
                Assert.That(second.IsHitTestVisible, Is.True);
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static Border CreateChild(double width) => new()
    {
        Width = width,
        Height = 20
    };

    private static Window ShowPanel(TrimmingStackPanel panel, double width)
    {
        panel.Width = width;
        var window = new Window
        {
            Width = 400,
            Height = 120,
            Content = panel
        };
        window.Show();
        window.UpdateLayout();
        return window;
    }
}
