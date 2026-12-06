using NSubstitute;
using Porta.Pty;

namespace Everywhere.Terminal.Tests;

public sealed class TerminalSessionCancellationTests
{
    [Test]
    public async Task CancelPendingRead_WhenIdlePipeIsStillReading_CancelsAndDrainsBeforeHandleClosure()
    {
        // Regression: abandoning a synchronous Windows pipe read made PTY Dispose block in
        // CloseHandle while another thread remained in ReadFile, hanging stop and app shutdown.
        using var reader = Substitute.For<Stream>();
        using var writer = new MemoryStream();
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int>? read = null;
        var readCount = 0;
        var readToken = CancellationToken.None;
        reader.ReadAsync(Arg.Any<Memory<byte>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            readCount++;
            readToken = call.Arg<CancellationToken>();
            read = release.Task.WaitAsync(readToken);
            return new ValueTask<int>(read);
        });
        var pty = Substitute.For<IPtyConnection>();
        pty.ReaderStream.Returns(reader);
        pty.WriterStream.Returns(writer);
        var session = new TerminalSession(pty, TerminalDimensions.Default);
        try
        {
            var first = await session.ReadOrIdleAsync(TimeSpan.FromMilliseconds(10), CancellationToken.None);
            var second = await session.ReadOrIdleAsync(TimeSpan.FromMilliseconds(10), CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(first, Is.EqualTo(TerminalReadOutcome.Idle));
                Assert.That(second, Is.EqualTo(TerminalReadOutcome.Idle));
                Assert.That(readCount, Is.EqualTo(1), "Idle polls must share the pending read, not lose output.");
                Assert.That(readToken.IsCancellationRequested, Is.False);
            });

            await session.CancelPendingReadAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Multiple(() =>
            {
                Assert.That(readToken.IsCancellationRequested, Is.True);
                Assert.That(read?.IsCompleted, Is.True, "No pending I/O may outlive native pipe closure.");
            });
            await session.CancelPendingReadAsync();
            pty.DidNotReceive().Dispose();
        }
        finally
        {
            release.TrySetResult(0);
            await session.CancelPendingReadAsync();
        }
    }
}