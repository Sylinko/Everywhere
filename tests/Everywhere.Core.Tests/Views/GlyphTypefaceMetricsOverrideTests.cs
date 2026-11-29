using System.Runtime.CompilerServices;
using Avalonia.Fonts.Inter;
using Avalonia.Headless.NUnit;
using Avalonia.Media;

namespace Everywhere.Core.Tests.Views;

/// <summary>
/// Guards the internal <see cref="GlyphTypeface"/> field layout relied upon by
/// <c>MacSystemFontCollection</c> to forward Core Text UI metrics without an IL patch.
/// </summary>
// TODO: Remove this contract test together with the UnsafeAccessors in MacSystemFontCollection once
// the custom Avalonia fork exposes an official API for platform-supplied FontMetrics.
[TestFixture]
public sealed class GlyphTypefaceMetricsOverrideTests
{
    [AvaloniaTest]
    public void UnsafeAccessorOverride_WhenAppliedToClone_UpdatesMetricsWithoutDisposingSharedPlatformTypeface()
    {
        using var collection = new InterFontCollection();
        var loaded = collection.TryGetGlyphTypeface("Inter", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out var sourceFace);
        Assert.That(loaded, Is.True);
        if (sourceFace is null)
        {
            Assert.Fail("Expected Inter glyph typeface to load.");
            return;
        }

        var originalMetrics = sourceFace.Metrics;
        var overriddenMetrics = originalMetrics with
        {
            Ascent = -1234,
            Descent = 321,
            LineGap = 0
        };

        var clone = new GlyphTypeface(sourceFace.PlatformTypeface, sourceFace.FontSimulations);
        GetOwnsPlatformTypefaceRef(clone) = false;
        GetMetricsRef(clone) = overriddenMetrics;

        Assert.Multiple(() =>
        {
            Assert.That(GetOwnsPlatformTypefaceRef(clone), Is.False);
            Assert.That(clone.Metrics, Is.EqualTo(overriddenMetrics));
            Assert.That(sourceFace.Metrics, Is.EqualTo(originalMetrics));
        });

        clone.Dispose();

        Assert.That(sourceFace.PlatformTypeface.TryGetStream(out var stream), Is.True);
        stream?.Dispose();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Metrics>k__BackingField")]
    private static extern ref FontMetrics GetMetricsRef(GlyphTypeface typeface);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_ownsPlatformTypeface")]
    private static extern ref bool GetOwnsPlatformTypefaceRef(GlyphTypeface typeface);
}
