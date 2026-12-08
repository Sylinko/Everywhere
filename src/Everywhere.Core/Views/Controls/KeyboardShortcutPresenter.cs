using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Input;
using Everywhere.Interop;
using ShadUI;

namespace Everywhere.Views;

/// <summary>
/// Displays a <see cref="KeyboardShortcut"/> with dynamically localized key names,
/// inheriting layout and modifier rendering from <see cref="KeyGesturePresenter"/>.
/// </summary>
public class KeyboardShortcutPresenter : KeyGesturePresenter
{
    /// <summary>
    /// Defines the <see cref="Shortcut"/> property.
    /// </summary>
    public static readonly StyledProperty<KeyboardShortcut> ShortcutProperty =
        AvaloniaProperty.Register<KeyboardShortcutPresenter, KeyboardShortcut>(nameof(Shortcut));

    /// <summary>
    /// Gets or sets the shortcut to display. An empty shortcut hides the presentation, including its border.
    /// </summary>
    public KeyboardShortcut Shortcut
    {
        get => GetValue(ShortcutProperty);
        set => SetValue(ShortcutProperty, value);
    }

    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(KeyGesturePresenter);

    private BindingExpressionBase? _keyNameBinding;

    /// <summary>
    /// Returns the localized display name for <paramref name="key"/> in the current UI language.
    /// </summary>
    public static string GetKeyName(Key key) =>
        TryGetLocalizedKey(key) is { } localeKey ? localeKey.I18N() : DefaultKeyNameTransformer(key);

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ShortcutProperty)
        {
            UpdatePresentation();
        }
    }

    /// <inheritdoc />
    protected override (Key Key, KeyModifiers Modifiers) GetDisplayedShortcut() =>
        (Shortcut.Key, Shortcut.Modifiers);

    /// <inheritdoc />
    protected override void OnClearInlines()
    {
        _keyNameBinding?.Dispose();
        _keyNameBinding = null;
    }

    /// <inheritdoc />
    protected override Inline CreateKeyInline(Key key)
    {
        if (TryGetLocalizedKey(key) is not { } localeKey)
        {
            return new Run(DefaultKeyNameTransformer(key));
        }

        var run = new Run();
        _keyNameBinding = run.Bind(Run.TextProperty, new DynamicLocaleKey(localeKey).ToBinding());
        return run;
    }

    private static string? TryGetLocalizedKey(Key key) => key switch
    {
        Key.Enter => LocaleKey.Common_KeyboardKey_Enter,
        Key.Space => LocaleKey.Common_KeyboardKey_Space,
        Key.Back => LocaleKey.Common_KeyboardKey_Backspace,
        Key.OemPlus or Key.Add => LocaleKey.Common_KeyboardKey_Plus,
        Key.OemMinus or Key.Subtract => LocaleKey.Common_KeyboardKey_Minus,
        _ => null
    };
}
