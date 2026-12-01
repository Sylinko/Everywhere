using Porta.Pty;

namespace Everywhere.Terminal;

/// <summary>
/// One shell-reported or synthesized command run within a live terminal execution.
/// The output buffer may keep changing until <see cref="WaitAsync"/> completes.
/// </summary>
public sealed class TerminalRun(
    string commandLine,
    int maxOutputLines = TerminalLineBuffer.DefaultMaxLines,
    ITerminalOutputSink? outputSink = null
)
{
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _lock = new();
    private int _isFinished;

    public TerminalLineBuffer Output { get; } = new(maxOutputLines, outputSink);

    public string OutputText => Output.GetText();

    public string CommandLine { get; private set; } = commandLine;

    public int? ExitCode { get; private set; }

    public PtyTermination? Termination { get; private set; }

    public bool IsOutputIncomplete { get; private set; }

    public Task Completion => _completion.Task;

    public Task WaitAsync(CancellationToken cancellationToken = default)
    {
        return _completion.Task.WaitAsync(cancellationToken);
    }

    internal void SetCommandLine(string commandLine, bool append = false)
    {
        if (string.IsNullOrEmpty(commandLine))
        {
            return;
        }

        lock (_lock)
        {
            if (!append || CommandLine.Length == 0)
            {
                CommandLine = commandLine;
            }
            else if (!CommandLine.Contains(commandLine, StringComparison.Ordinal))
            {
                CommandLine += "\n" + commandLine;
            }
        }
    }

    internal void Complete(int? exitCode, PtyTermination? termination = null, bool isOutputIncomplete = false)
    {
        Finish(exitCode, termination, isOutputIncomplete);
    }

    internal void Timeout()
    {
        Finish(ExitCode, Termination, IsOutputIncomplete);
    }

    internal void Cancel()
    {
        if (Interlocked.Exchange(ref _isFinished, 1) != 0)
        {
            return;
        }

        Output.FlushToOutputSink();
        _completion.TrySetCanceled();
    }

    internal void Fail(Exception exception)
    {
        if (Interlocked.Exchange(ref _isFinished, 1) != 0)
        {
            return;
        }

        Output.FlushToOutputSink();
        _completion.TrySetException(exception);
    }

    private void Finish(int? exitCode, PtyTermination? termination, bool isOutputIncomplete)
    {
        if (Interlocked.Exchange(ref _isFinished, 1) != 0)
        {
            return;
        }

        lock (_lock)
        {
            ExitCode = exitCode;
            Termination = termination;
            IsOutputIncomplete = isOutputIncomplete;
        }

        Output.FlushToOutputSink();

        _completion.TrySetResult();
    }
}
