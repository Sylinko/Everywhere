using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Avalonia.Media;
using Everywhere.Chat.Permissions;
using KubaiIcons.Avalonia;
using Tabler.Avalonia;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Everywhere.Harness;

namespace Everywhere.Chat.Plugins.BuiltIn;

public sealed class OfficeCLIPlugin : BuiltInChatPlugin
{
    /// <inheritdoc />
    public override IDynamicLocaleKey HeaderKey { get; } = new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_OfficeCLI_Header);

    /// <inheritdoc />
    public override IDynamicLocaleKey DescriptionKey { get; } = new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_OfficeCLI_Description);

    /// <inheritdoc />
    public override TablerIconKind? Icon => TablerIconKind.BrandOffice;

    /// <inheritdoc />
    public override ChatPluginBeautifulIcon? BeautifulIcon { get; } =
        new ChatPluginBeautifulIcon.KubaiLayered(KubaiLayeredIconKind.FileText, Color.FromRgb(0xE0, 0x4F, 0x26));

    private readonly ILogger<OfficeCLIPlugin> _logger;
    private readonly string _executablePath;

    public OfficeCLIPlugin(ILogger<OfficeCLIPlugin> logger) : base("officecli")
    {
        _logger = logger;

#if WINDOWS
        _executablePath = Path.Combine(AppContext.BaseDirectory, "officecli.exe");
#elif OSX
        _executablePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "MonoBundle", "officecli"));
#elif LINUX
        _executablePath = Path.Combine(AppContext.BaseDirectory, "officecli");
#else
#error Unsupported platform
#endif

        _functionsSource.Add(
            new NativeChatFunction(
                ExecuteAsync,
                ChatFunctionPermissions.FileAccess,
                TablerIconKind.BrandOffice,
                supportsBackgrounding: true,
                beforeCallHook: CreateCommandPreview));
    }

    [ChatFunction("officecli")]
    [Description(
        """
        AI-friendly CLI for .docx, .xlsx, .pptx. Single binary, no dependencies, no Office installation needed.
        This tool allows you to call `officecli` directly without having to install or locate the executable.
        Please use the `read_file` tool to read the `officecli` skill file listed in `<skills>` to get detailed calling instructions.
        """)]
    [DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_OfficeCLI_Header, LocaleKey.Empty)]
    private async Task<string> ExecuteAsync(
        [FromChatServices] IChatPluginUserInterface userInterface,
        string commandLine,
        CancellationToken cancellationToken
    )
    {
        await userInterface.SetActivityPreviewAsync(new ChatPluginCommandActivityPreview(commandLine));
        await userInterface.DisplaySink.AppendBlockAsync(new ChatPluginCodeBlockDisplayBlock(commandLine, "bash"));

        if (commandLine.StartsWith("officecli"))
        {
            commandLine = commandLine[9..].Trim();
        }
        else
        {
            commandLine = commandLine.Trim();
        }

        using var process = Process.Start(
            new ProcessStartInfo
            {
                FileName = _executablePath,
                Arguments = commandLine,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                Environment =
                {
                    ["OFFICECLI_NO_AUTO_INSTALL"] = "1",
                    ["OFFICECLI_SKIP_UPDATE"] = "1",
                }
            });

        if (process is null)
        {
            throw new InvalidOperationException("Failed to start the officecli process.");
        }

        await using var cancellationRegistration = cancellationToken.Register(() =>
        {
            try
            {
                // ReSharper disable once AccessToDisposedClosure
                if (!process.HasExited)
                {
                    // ReSharper disable once AccessToDisposedClosure
                    process.Kill();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to kill the officecli process.");
            }
        });

        // Start both drains before waiting for either result. Reading one redirected pipe to completion
        // before the other can deadlock when the child fills the unread pipe's buffer.
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);

        await process.WaitForExitAsync(cancellationToken);
        var output = await outputTask;
        var error = await errorTask;

        var hasOutput = !output.IsNullOrEmpty();
        var hasError = !error.IsNullOrEmpty();

        if (!hasOutput && !hasError)
        {
            return $"officecli exited with code {process.ExitCode}. No output was produced.";
        }

        if (!hasOutput || !hasError)
        {
            return hasOutput ? output : error;
        }

        var builder = new StringBuilder();
        builder.AppendLine(process.ExitCode != 0 ? $"<result exit_code=\"{process.ExitCode}\">" : "<result>");
        builder.AppendLine("<stdout>");
        builder.AppendLine(output.TrimEnd());
        builder.AppendLine("</stdout>");
        builder.AppendLine("<stderr>");
        builder.AppendLine(error.TrimEnd());
        builder.AppendLine("</stderr>");
        builder.Append("</result>");

        return builder.ToString();
    }

    /// <summary>
    /// Renders the command line argument as a code block for approval prompts and fallback display.
    /// </summary>
    private static ChatPluginDisplayBlock? CreateCommandPreview(FunctionCallContent content)
    {
        return content.Arguments?.TryGetString("commandLine", out var commandLine) == true &&
            !string.IsNullOrWhiteSpace(commandLine) ?
            new ChatPluginCodeBlockDisplayBlock(commandLine, "bash") :
            null;
    }
}
