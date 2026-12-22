using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Everywhere.Core.I18N;
using Everywhere.I18N;
using Everywhere.Views;

namespace Everywhere.Core.Tests.Views;

[TestFixture]
[NonParallelizable]
public sealed class KeyboardShortcutPresenterTests
{
    [TestCase(Key.Left, "←")]
    [TestCase(Key.Up, "↑")]
    [TestCase(Key.Right, "→")]
    [TestCase(Key.Down, "↓")]
    [TestCase(Key.OemTilde, "`")]
    [TestCase(Key.OemComma, ",")]
    [TestCase(Key.OemPeriod, ".")]
    [TestCase(Key.OemQuestion, "/")]
    [TestCase(Key.OemSemicolon, ";")]
    [TestCase(Key.OemQuotes, "'")]
    [TestCase(Key.OemOpenBrackets, "[")]
    [TestCase(Key.OemCloseBrackets, "]")]
    [TestCase(Key.OemPipe, "\\")]
    [TestCase(Key.OemBackslash, "\\")]
    [TestCase(Key.PageUp, "PgUp")]
    [TestCase(Key.PageDown, "PgDn")]
    [TestCase(Key.Insert, "Ins")]
    [TestCase(Key.PrintScreen, "PrtSc")]
    [TestCase(Key.CapsLock, "CapsLock")]
    [TestCase(Key.Scroll, "ScrLk")]
    [TestCase(Key.NumLock, "NumLock")]
    [TestCase(Key.NumPad0, "Num 0")]
    [TestCase(Key.NumPad5, "Num 5")]
    [TestCase(Key.NumPad9, "Num 9")]
    [TestCase(Key.Multiply, "Num *")]
    [TestCase(Key.Divide, "Num /")]
    [TestCase(Key.Decimal, "Num .")]
    public void GetKeyName_ForStaticSymbolAndNavigationKeys_ReturnsExpectedDisplayName(Key key, string expected)
    {
        Assert.That(KeyboardShortcutPresenter.GetKeyName(key), Is.EqualTo(expected));
    }

    [AvaloniaTest]
    public void GetKeyName_ForLocalizedKeys_UsesLocalizedResourceValue()
    {
        var cases = new (Key Key, string LocaleKey)[]
        {
            (Key.Enter, LocaleKey.Common_KeyboardKey_Enter),
            (Key.Space, LocaleKey.Common_KeyboardKey_Space),
            (Key.Back, LocaleKey.Common_KeyboardKey_Backspace),
            (Key.OemPlus, LocaleKey.Common_KeyboardKey_Plus),
            (Key.Add, LocaleKey.Common_KeyboardKey_Plus),
            (Key.OemMinus, LocaleKey.Common_KeyboardKey_Minus),
            (Key.Subtract, LocaleKey.Common_KeyboardKey_Minus)
        };
        var previousLocale = LocaleManager.CurrentLocale;
        LocaleManager.CurrentLocale = LocaleName.En;
        try
        {
            using (Assert.EnterMultipleScope())
            {
                foreach (var (key, expectedLocaleKey) in cases)
                {
                    Assert.That(KeyboardShortcutPresenter.GetKeyName(key), Is.EqualTo(expectedLocaleKey.I18N()));
                }
            }
        }
        finally
        {
            LocaleManager.CurrentLocale = previousLocale;
        }
    }
}
