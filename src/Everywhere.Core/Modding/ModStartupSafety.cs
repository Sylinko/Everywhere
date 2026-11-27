using Everywhere.Common;
using Everywhere.Interop;
using Everywhere.Modding.Hosting.Management;

namespace Everywhere.Modding;

/// <summary>
/// Captures the pre-UI mod startup safety decision derived from command-line flags and previous crash state.
/// </summary>
public sealed record ModStartupDecision(ModLaunchMode LaunchMode, ModSafeModeReason SafeModeReason, bool ShouldExit = false);

/// <summary>
/// Resolves mod safe-mode flags and handles unattributed unclean-boot recovery prompts before Avalonia startup.
/// </summary>
public static class ModStartupSafety
{
    /// <summary>
    /// Command-line switch enabling built-in mods only while keeping third-party mods disabled.
    /// </summary>
    public const string SafeModeArgument = "--safe-mode";

    /// <summary>
    /// Command-line switch disabling all mod activations for diagnostic startup.
    /// </summary>
    public const string NoModsArgument = "--no-mods";

    /// <summary>
    /// Evaluates <paramref name="args"/> and any unattributed active boot sentinel to determine how mods should start.
    /// </summary>
    public static ModStartupDecision Resolve(
        string[] args,
        string? bootGuardFilePath = null,
        NativeMessageBoxHandler? promptHandler = null
    )
    {
        if (args.AsValueEnumerable().Any(static arg => string.Equals(arg, NoModsArgument, StringComparison.OrdinalIgnoreCase)))
        {
            return new ModStartupDecision(ModLaunchMode.NoMods, ModSafeModeReason.CommandLine);
        }

        if (args.AsValueEnumerable().Any(static arg => string.Equals(arg, SafeModeArgument, StringComparison.OrdinalIgnoreCase)))
        {
            return new ModStartupDecision(ModLaunchMode.SafeMode, ModSafeModeReason.CommandLine);
        }

        var path = bootGuardFilePath ?? Path.Combine(RuntimeConstants.ConfigurationFolderPath, ModBootGuard.DefaultFileName);
        var document = new ModBootGuard(path).TryRead();
        if (document is not { IsActive: true } ||
            !string.IsNullOrWhiteSpace(document.BlamedModId) ||
            document.CandidateModIds.Length == 0)
        {
            return new ModStartupDecision(ModLaunchMode.Normal, ModSafeModeReason.None);
        }

        var show = promptHandler ?? NativeMessageBox.Show;
        string title;
        string message;
        try
        {
            title = LocaleKey.ModSafety_CrashRecoveryDialog_Title.I18N();
            message = LocaleKey.ModSafety_CrashRecoveryDialog_Message.I18N().Format(string.Join(", ", document.CandidateModIds));
        }
        catch
        {
            title = "Everywhere Safe Mode Recovery";
            message =
                $"Everywhere exited unexpectedly while loading third-party mods ({string.Join(", ", document.CandidateModIds)}).\n\n" +
                "Click Yes to start in Safe Mode (built-in mods only), No to retry normal startup, or Cancel to exit.";
        }

        var choice = show(title, message, NativeMessageBoxButtons.YesNoCancel, NativeMessageBoxIcon.Warning);
        return choice switch
        {
            NativeMessageBoxResult.Yes => new ModStartupDecision(ModLaunchMode.SafeMode, ModSafeModeReason.CrashRecovery),
            NativeMessageBoxResult.No => new ModStartupDecision(ModLaunchMode.Normal, ModSafeModeReason.None),
            _ => new ModStartupDecision(ModLaunchMode.Normal, ModSafeModeReason.None, ShouldExit: true)
        };
    }
}
