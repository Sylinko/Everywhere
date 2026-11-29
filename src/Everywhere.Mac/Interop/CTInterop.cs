using System.Runtime.InteropServices;

namespace Everywhere.Mac.Interop;

internal static partial class CTInterop
{
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CoreText = "/System/Library/Frameworks/CoreText.framework/CoreText";

    public const uint UIFontSystem = 2;
    public const uint UIFontEmphasizedSystem = 3;

    [LibraryImport(CoreText)]
    public static partial nint CTFontCreateUIFontForLanguage(uint uiType, double size, nint language);

    [LibraryImport(CoreText)]
    public static partial nint CTFontCreateForStringWithLanguage(
        nint currentFont,
        nint @string,
        CFRange range,
        nint language
    );

    [LibraryImport(CoreText)]
    public static partial nint CTFontCopyFamilyName(nint font);

    [LibraryImport(CoreText)]
    public static partial double CTFontGetAscent(nint font);

    [LibraryImport(CoreText)]
    public static partial double CTFontGetDescent(nint font);

    [LibraryImport(CoreText)]
    public static partial double CTFontGetLeading(nint font);

    [LibraryImport(CoreFoundation)]
    private static unsafe partial nint CFStringCreateWithCharacters(nint allocator, char* chars, nint numChars);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFStringGetLength(nint theString);

    [LibraryImport(CoreFoundation)]
    private static unsafe partial void CFStringGetCharacters(nint theString, CFRange range, char* buffer);

    public static unsafe nint CreateCFString(string value)
    {
        fixed (char* ptr = value)
        {
            return CFStringCreateWithCharacters(0, ptr, value.Length);
        }
    }

    public static string? CopyManagedString(nint cfString)
    {
        if (cfString == 0) return null;

        var length = (int)CFStringGetLength(cfString);
        if (length == 0) return string.Empty;

        return string.Create(
            length,
            cfString,
            static (span, handle) =>
            {
                unsafe
                {
                    fixed (char* ptr = span)
                    {
                        CFStringGetCharacters(handle, new CFRange(0, span.Length), ptr);
                    }
                }
            });
    }

    public static string? TakeManagedString(nint cfString)
    {
        if (cfString == 0) return null;

        try
        {
            return CopyManagedString(cfString);
        }
        finally
        {
            CFInterop.CFRelease(cfString);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public readonly record struct CFRange(nint Location, nint Length);
}
