namespace Everywhere.Terminal;

/// <summary>
/// Receives finalized terminal output lines evicted from scrollback as well as remaining lines
/// flushed when a terminal run finishes.
/// </summary>
public interface ITerminalOutputSink
{
    /// <summary>
    /// Writes a single finalized terminal line (without a trailing newline).
    /// </summary>
    /// <param name="line">The finalized line text.</param>
    void WriteLine(string line);
}
