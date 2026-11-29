using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Everywhere.Mac.Interop;
using Everywhere.Views;
using Serilog;

namespace Everywhere.Mac.Common;

/// <summary>
/// Registers macOS Core Text-backed system UI font selection and metrics for Avalonia.
/// </summary>
public static class MacSystemFontsAppBuilderExtensions
{
    /// <summary>
    /// Configures the application to use Core Text system UI font selection and line metrics on macOS.
    /// </summary>
    public static AppBuilder WithMacSystemFonts(this AppBuilder builder)
    {
        return builder
            .With(
                new FontManagerOptions
                {
                    // Keep the default fallback family aligned with San Francisco for any caller resolving $Default directly.
                    DefaultFamilyName = NSFont.SystemFontOfSize(0)?.FamilyName
                })
            .ConfigureFonts(fontManager =>
            {
                var collection = new MacSystemFontCollection();
                fontManager.AddFontCollection(collection);
                AppearanceManager.Shared.SetDefaultFontFamilyResolver(collection.GetDefaultFontFamily);
            });
    }
}

/// <summary>
/// Resolves macOS system UI primary and fallback faces through Core Text while forwarding Core Text's
/// normalized UI line metrics to Avalonia <see cref="GlyphTypeface"/> instances.
/// </summary>
public sealed class MacSystemFontCollection : IFontCollection
{
    private const string CollectionScheme = "fonts:EverywhereMacUI";
    private const string SystemFamilyName = "ui-system";
    private const string LanguageFamilyPrefix = "ui-";
    private const double ReferenceFontSize = 14d;

    /// <inheritdoc />
    public Uri Key { get; } = new(CollectionScheme);

    /// <inheritdoc />
    public int Count => _virtualFamilies.Length;

    /// <inheritdoc />
    public FontFamily this[int index] => _virtualFamilies[index];

    private readonly FontFamily[] _virtualFamilies;
    private readonly Dictionary<string, string?> _virtualFamilyLanguages;
    private readonly ConcurrentDictionary<LocaleName, FontFamily> _localeFontFamilies = new();
    private readonly Lock _nativeLock = new();
    private readonly Dictionary<PrimaryFontKey, PrimaryFontEntry> _primaryFonts = new();
    private readonly ConcurrentDictionary<FallbackMetricsKey, NativeLineMetrics> _fallbackMetrics = new();
    private readonly ConcurrentDictionary<GlyphCacheKey, GlyphTypeface> _glyphTypefaces = new();

    private bool _isDisposed;
    private volatile bool _isMetricsOverrideBroken;

    public MacSystemFontCollection()
    {
        var locales = Enum.GetValues<LocaleName>();
        var families = new FontFamily[locales.Length + 1];
        var languages = new Dictionary<string, string?>(locales.Length + 1, StringComparer.OrdinalIgnoreCase);

        families[0] = new FontFamily($"{CollectionScheme}#{SystemFamilyName}");
        languages[SystemFamilyName] = null;

        for (var i = 0; i < locales.Length; i++)
        {
            var locale = locales[i];
            var cultureName = locale.ToCultureInfo().Name;
            var familyName = $"{LanguageFamilyPrefix}{cultureName}";
            var fontFamily = new FontFamily($"{CollectionScheme}#{familyName}");
            families[i + 1] = fontFamily;
            languages[familyName] = cultureName;
        }

        _virtualFamilies = families;
        _virtualFamilyLanguages = languages;
    }

    /// <summary>
    /// Returns the virtual UI <see cref="FontFamily"/> corresponding to <paramref name="locale"/>.
    /// </summary>
    public FontFamily GetDefaultFontFamily(LocaleName locale)
    {
        if (locale == LocaleManager.SystemLocale) return _virtualFamilies[0];

        return _localeFontFamilies.GetOrAdd(
            locale,
            static (targetLocale, _) =>
            {
                var familyName = $"{LanguageFamilyPrefix}{targetLocale.ToCultureInfo().Name}";
                return new FontFamily($"{CollectionScheme}#{familyName}");
            },
            this);
    }

    /// <inheritdoc />
    public IEnumerator<FontFamily> GetEnumerator() => ((IEnumerable<FontFamily>)_virtualFamilies).GetEnumerator();

    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator() => _virtualFamilies.GetEnumerator();

    /// <inheritdoc />
    public bool TryGetGlyphTypeface(
        string familyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out GlyphTypeface? glyphTypeface
    )
    {
        if (Volatile.Read(ref _isDisposed))
        {
            glyphTypeface = null;
            return false;
        }

        var uiType = GetUiFontType(weight);
        if (_virtualFamilyLanguages.TryGetValue(familyName, out var language))
        {
            if (!TryGetPrimaryFont(language, uiType, out var primaryEntry) ||
                !TryResolveSystemGlyphTypeface(primaryEntry.FamilyName, style, weight, stretch, out var systemFace))
            {
                glyphTypeface = null;
                return false;
            }

            glyphTypeface = GetOrCreateMetricAdjustedTypeface(primaryEntry.FamilyName, style, weight, stretch, systemFace, primaryEntry.Metrics);
            return true;
        }

        if (!TryResolveSystemGlyphTypeface(familyName, style, weight, stretch, out var fallbackSystemFace))
        {
            glyphTypeface = null;
            return false;
        }

        if (_fallbackMetrics.TryGetValue(new FallbackMetricsKey(familyName, uiType), out var fallbackMetrics))
        {
            glyphTypeface = GetOrCreateMetricAdjustedTypeface(familyName, style, weight, stretch, fallbackSystemFace, fallbackMetrics);
            return true;
        }

        glyphTypeface = fallbackSystemFace;
        return true;
    }

    /// <inheritdoc />
    public bool TryGetNearestMatch(
        string familyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out GlyphTypeface? glyphTypeface
    ) => TryGetGlyphTypeface(familyName, style, weight, stretch, out glyphTypeface);

    /// <inheritdoc />
    public bool TryMatchCharacter(
        int codepoint,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        string? familyName,
        CultureInfo? culture,
        out Typeface typeface
    )
    {
        if (Volatile.Read(ref _isDisposed))
        {
            typeface = default;
            return false;
        }

        string? language = null;
        if (familyName is not null && _virtualFamilyLanguages.TryGetValue(familyName, out var virtualLanguage))
        {
            language = virtualLanguage;
        }
        else if (!string.IsNullOrEmpty(culture?.Name))
        {
            language = culture.Name;
        }

        var uiType = GetUiFontType(weight);
        if (!TryGetRetainedPrimaryHandle(language, uiType, out var primaryHandle))
        {
            typeface = default;
            return false;
        }

        nint textCfString = 0;
        nint languageCfString = 0;
        nint fallbackFont = 0;
        try
        {
            var utf16 = char.ConvertFromUtf32(codepoint);
            textCfString = CTInterop.CreateCFString(utf16);
            if (textCfString == 0)
            {
                typeface = default;
                return false;
            }

            if (!string.IsNullOrEmpty(language))
            {
                languageCfString = CTInterop.CreateCFString(language);
            }

            fallbackFont = CTInterop.CTFontCreateForStringWithLanguage(
                primaryHandle,
                textCfString,
                new CTInterop.CFRange(0, utf16.Length),
                languageCfString);
            if (fallbackFont == 0)
            {
                typeface = default;
                return false;
            }

            var fallbackFamily = CTInterop.TakeManagedString(CTInterop.CTFontCopyFamilyName(fallbackFont));
            if (string.IsNullOrEmpty(fallbackFamily) ||
                string.Equals(fallbackFamily, ".LastResort", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fallbackFamily, "LastResort", StringComparison.OrdinalIgnoreCase) ||
                !TryResolveSystemGlyphTypeface(fallbackFamily, style, weight, stretch, out var systemFace) ||
                !systemFace.CharacterToGlyphMap.TryGetGlyph(codepoint, out var glyph) ||
                glyph == 0)
            {
                typeface = default;
                return false;
            }

            var nativeMetrics = ReadNativeLineMetrics(fallbackFont);
            _fallbackMetrics[new FallbackMetricsKey(fallbackFamily, uiType)] = nativeMetrics;
            GetOrCreateMetricAdjustedTypeface(fallbackFamily, style, weight, stretch, systemFace, nativeMetrics);

            typeface = new Typeface(new FontFamily($"{CollectionScheme}#{fallbackFamily}"), style, weight, stretch);
            return true;
        }
        finally
        {
            if (fallbackFont != 0) CFInterop.CFRelease(fallbackFont);
            if (languageCfString != 0) CFInterop.CFRelease(languageCfString);
            if (textCfString != 0) CFInterop.CFRelease(textCfString);
            CFInterop.CFRelease(primaryHandle);
        }
    }

    /// <inheritdoc />
    public bool TryGetFamilyTypefaces(string familyName, [NotNullWhen(true)] out IReadOnlyList<Typeface>? familyTypefaces)
    {
        if (Volatile.Read(ref _isDisposed))
        {
            familyTypefaces = null;
            return false;
        }

        if (!_virtualFamilyLanguages.TryGetValue(familyName, out var language))
        {
            return FontManager.Current.SystemFonts.TryGetFamilyTypefaces(familyName, out familyTypefaces);
        }

        if (TryGetPrimaryFont(language, CTInterop.UIFontSystem, out var primaryEntry))
        {
            return FontManager.Current.SystemFonts.TryGetFamilyTypefaces(primaryEntry.FamilyName, out familyTypefaces);
        }

        familyTypefaces = null;
        return false;
    }

    /// <inheritdoc />
    public bool TryCreateSyntheticGlyphTypeface(
        GlyphTypeface glyphTypeface,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out GlyphTypeface? syntheticGlyphTypeface
    )
    {
        if (Volatile.Read(ref _isDisposed))
        {
            syntheticGlyphTypeface = null;
            return false;
        }

        if (!FontManager.Current.SystemFonts.TryCreateSyntheticGlyphTypeface(
                glyphTypeface,
                style,
                weight,
                stretch,
                out var systemSynthetic))
        {
            syntheticGlyphTypeface = null;
            return false;
        }

        if (systemSynthetic.Metrics == glyphTypeface.Metrics || _isMetricsOverrideBroken)
        {
            syntheticGlyphTypeface = systemSynthetic;
            return true;
        }

        syntheticGlyphTypeface = CreateMetricAdjustedClone(systemSynthetic, glyphTypeface.Metrics);
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        List<nint> handlesToRelease;
        lock (_nativeLock)
        {
            if (_isDisposed) return;

            _isDisposed = true;
            handlesToRelease = new List<nint>(_primaryFonts.Count);
            foreach (var entry in _primaryFonts.Values)
            {
                handlesToRelease.Add(entry.Handle);
            }

            _primaryFonts.Clear();
        }

        foreach (var handle in handlesToRelease)
        {
            if (handle != 0) CFInterop.CFRelease(handle);
        }

        foreach (var typeface in _glyphTypefaces.Values)
        {
            typeface.Dispose();
        }
        _glyphTypefaces.Clear();
        _fallbackMetrics.Clear();
    }

    private bool TryGetPrimaryFont(string? language, uint uiType, out PrimaryFontEntry entry)
    {
        var key = new PrimaryFontKey(language, uiType);
        lock (_nativeLock)
        {
            if (_isDisposed)
            {
                entry = default;
                return false;
            }

            if (_primaryFonts.TryGetValue(key, out entry)) return true;
        }

        if (!TryCreatePrimaryFont(language, uiType, out var created))
        {
            entry = default;
            return false;
        }

        lock (_nativeLock)
        {
            if (_isDisposed)
            {
                CFInterop.CFRelease(created.Handle);
                entry = default;
                return false;
            }

            if (_primaryFonts.TryGetValue(key, out entry))
            {
                CFInterop.CFRelease(created.Handle);
                return true;
            }

            _primaryFonts[key] = created;
            entry = created;
            return true;
        }
    }

    private bool TryGetRetainedPrimaryHandle(string? language, uint uiType, out nint handle)
    {
        var key = new PrimaryFontKey(language, uiType);
        lock (_nativeLock)
        {
            if (!_isDisposed && _primaryFonts.TryGetValue(key, out var existing))
            {
                handle = CFInterop.CFRetain(existing.Handle);
                return handle != 0;
            }
        }

        if (!TryCreatePrimaryFont(language, uiType, out var created))
        {
            handle = 0;
            return false;
        }

        lock (_nativeLock)
        {
            if (_isDisposed)
            {
                CFInterop.CFRelease(created.Handle);
                handle = 0;
                return false;
            }

            if (_primaryFonts.TryGetValue(key, out var existing))
            {
                CFInterop.CFRelease(created.Handle);
                handle = CFInterop.CFRetain(existing.Handle);
                return handle != 0;
            }

            _primaryFonts[key] = created;
            handle = CFInterop.CFRetain(created.Handle);
            return handle != 0;
        }
    }

    private static bool TryCreatePrimaryFont(string? language, uint uiType, out PrimaryFontEntry entry)
    {
        nint languageCfString = 0;
        nint fontHandle = 0;
        try
        {
            if (!string.IsNullOrEmpty(language))
            {
                languageCfString = CTInterop.CreateCFString(language);
            }

            fontHandle = CTInterop.CTFontCreateUIFontForLanguage(uiType, ReferenceFontSize, languageCfString);
            if (fontHandle == 0)
            {
                entry = default;
                return false;
            }

            var familyName = CTInterop.TakeManagedString(CTInterop.CTFontCopyFamilyName(fontHandle));
            if (string.IsNullOrEmpty(familyName))
            {
                CFInterop.CFRelease(fontHandle);
                fontHandle = 0;
                entry = default;
                return false;
            }

            entry = new PrimaryFontEntry(fontHandle, familyName, ReadNativeLineMetrics(fontHandle));
            fontHandle = 0;
            return true;
        }
        finally
        {
            if (fontHandle != 0) CFInterop.CFRelease(fontHandle);
            if (languageCfString != 0) CFInterop.CFRelease(languageCfString);
        }
    }

    private static bool TryResolveSystemGlyphTypeface(
        string familyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out GlyphTypeface? glyphTypeface
    )
    {
        var systemFonts = FontManager.Current.SystemFonts;
        return systemFonts.TryGetGlyphTypeface(familyName, style, weight, stretch, out glyphTypeface) ||
            systemFonts.TryGetNearestMatch(familyName, style, weight, stretch, out glyphTypeface);
    }

    private GlyphTypeface GetOrCreateMetricAdjustedTypeface(
        string concreteFamilyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        GlyphTypeface systemFace,
        NativeLineMetrics nativeMetrics
    )
    {
        if (_isMetricsOverrideBroken) return systemFace;

        var adjustedMetrics = AdjustMetrics(systemFace.Metrics, nativeMetrics);
        if (adjustedMetrics == systemFace.Metrics) return systemFace;

        var cacheKey = new GlyphCacheKey(
            concreteFamilyName,
            style,
            weight,
            stretch,
            systemFace.FontSimulations,
            adjustedMetrics);

        if (_glyphTypefaces.TryGetValue(cacheKey, out var cached)) return cached;

        var cloned = CreateMetricAdjustedClone(systemFace, adjustedMetrics);
        if (ReferenceEquals(cloned, systemFace)) return systemFace;

        if (_glyphTypefaces.TryAdd(cacheKey, cloned)) return cloned;

        cloned.Dispose();
        return _glyphTypefaces.TryGetValue(cacheKey, out var existing) ? existing : systemFace;
    }

    private GlyphTypeface CreateMetricAdjustedClone(GlyphTypeface systemFace, FontMetrics adjustedMetrics)
    {
        try
        {
            // Construct an isolated GlyphTypeface backed by SystemFonts' IPlatformTypeface so we never mutate
            // shared SystemFonts instances, then immediately clear _ownsPlatformTypeface and apply Core Text's
            // UI metrics before publishing the instance.
            var clone = new GlyphTypeface(systemFace.PlatformTypeface, systemFace.FontSimulations);
            GetOwnsPlatformTypefaceRef(clone) = false;
            GetMetricsRef(clone) = adjustedMetrics;
            return clone;
        }
        catch (Exception ex) when (ex is MissingFieldException or FieldAccessException or TypeLoadException)
        {
            if (!_isMetricsOverrideBroken)
            {
                _isMetricsOverrideBroken = true;
                Log.ForContext<MacSystemFontCollection>()
                    .Warning(
                        ex,
                        "Failed to apply Core Text metrics override to Avalonia GlyphTypeface; falling back to system font metrics.");
            }

            return systemFace;
        }
    }

    // TODO: When updating the custom Avalonia fork, add an official API on GlyphTypeface / IPlatformTypeface
    // to supply platform-computed FontMetrics directly (macOS Core Text applies UI metric overrides in memory
    // that are lost when Avalonia re-parses raw OpenType hhea/OS2 tables), then remove these UnsafeAccessors
    // and the companion GlyphTypefaceMetricsOverrideTests contract test.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Metrics>k__BackingField")]
    private static extern ref FontMetrics GetMetricsRef(GlyphTypeface typeface);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_ownsPlatformTypeface")]
    private static extern ref bool GetOwnsPlatformTypefaceRef(GlyphTypeface typeface);

    private static FontMetrics AdjustMetrics(FontMetrics baseMetrics, NativeLineMetrics nativeMetrics)
    {
        var scale = baseMetrics.DesignEmHeight / ReferenceFontSize;
        return baseMetrics with
        {
            Ascent = -(int)Math.Round(nativeMetrics.Ascent * scale),
            Descent = (int)Math.Round(nativeMetrics.Descent * scale),
            LineGap = (int)Math.Round(nativeMetrics.Leading * scale)
        };
    }

    private static NativeLineMetrics ReadNativeLineMetrics(nint ctFont) =>
        new(CTInterop.CTFontGetAscent(ctFont), CTInterop.CTFontGetDescent(ctFont), CTInterop.CTFontGetLeading(ctFont));

    private static uint GetUiFontType(FontWeight weight) =>
        weight >= FontWeight.SemiBold ? CTInterop.UIFontEmphasizedSystem : CTInterop.UIFontSystem;

    private readonly record struct PrimaryFontKey(string? Language, uint UiType);

    private readonly record struct PrimaryFontEntry(nint Handle, string FamilyName, NativeLineMetrics Metrics);

    private readonly record struct FallbackMetricsKey(string FamilyName, uint UiType);

    private readonly record struct NativeLineMetrics(double Ascent, double Descent, double Leading);

    private readonly record struct GlyphCacheKey(
        string ConcreteFamilyName,
        FontStyle Style,
        FontWeight Weight,
        FontStretch Stretch,
        FontSimulations FontSimulations,
        FontMetrics Metrics
    );
}
