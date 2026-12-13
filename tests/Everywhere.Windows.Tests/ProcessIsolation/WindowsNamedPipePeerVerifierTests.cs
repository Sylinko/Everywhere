using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using Everywhere.ProcessIsolation.Rpc;
using Everywhere.Windows.ProcessIsolation;
using Windows.Win32.Foundation;

namespace Everywhere.Windows.Tests.ProcessIsolation;

[Platform("Win")]
public sealed class WindowsNamedPipePeerVerifierTests
{
    [Test]
    public async Task VerifyClientAndServer_WithSameProcessNamedPipe_Succeeds()
    {
        var pipeName = $"Everywhere.Test.PeerVerifier.{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        await using var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        var acceptTask = server.WaitForConnectionAsync();
        await client.ConnectAsync(5000);
        await acceptTask;

        WindowsNamedPipePeerVerifier.Instance.VerifyClient(server);
        WindowsNamedPipePeerVerifier.Instance.VerifyServer(client);
    }

    [Test]
    public void VerifyImage_WhenPeerRunsDifferentExecutable_ThrowsRpcProtocolException()
    {
        using var child = Process.Start(
            new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = "/c more",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true
            }) ?? throw new AssertionException("Failed to start child process.");

        var childProcessId = checked((uint)child.Id);
        try
        {
            var exception = Assert.Throws<RpcProtocolException>(() =>
                VerifyImage(null, childProcessId, "client"));
            Assert.That(exception?.Message, Does.Contain("expected application image"));
        }
        finally
        {
            TryTerminateProcess(child);
        }
    }

    [Test]
    public void QueryNativeImagePath_WhenProcessLaunchedThroughDirectoryJunction_MatchesDirectLaunch()
    {
        var targetDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var directExecutablePath = Path.Combine(targetDirectory, "Everywhere.Watchdog.exe");
        Assert.That(File.Exists(directExecutablePath), Is.True, $"Missing test executable at '{directExecutablePath}'.");

        var tempRoot = Path.Combine(Path.GetTempPath(), $"everywhere-junction-test-{Guid.NewGuid():N}");
        var junctionDirectory = Path.Combine(tempRoot, "current");
        Directory.CreateDirectory(tempRoot);

        Process? junctionProcess = null;
        Process? directProcess = null;
        try
        {
            CreateDirectoryJunction(junctionDirectory, targetDirectory);

            var junctionExecutablePath = Path.Combine(junctionDirectory, "Everywhere.Watchdog.exe");
            junctionProcess = StartIdleWatchdogProcess(junctionExecutablePath);
            directProcess = StartIdleWatchdogProcess(directExecutablePath);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(junctionProcess.HasExited, Is.False);
                Assert.That(directProcess.HasExited, Is.False);
            }

            var junctionImagePath = QueryNativeImagePath(null, new HANDLE(junctionProcess.Handle), "junction");
            var directImagePath = QueryNativeImagePath(null, new HANDLE(directProcess.Handle), "direct");

            Assert.That(junctionImagePath, Is.EqualTo(directImagePath).IgnoreCase);
            Assert.That(junctionImagePath, Does.Not.Contain($"\\{Path.GetFileName(junctionDirectory)}\\").IgnoreCase);
        }
        finally
        {
            TryTerminateProcess(junctionProcess);
            TryTerminateProcess(directProcess);

            if (Directory.Exists(junctionDirectory))
            {
                // Delete the reparse point itself first so recursive cleanup never touches the target test output.
                Directory.Delete(junctionDirectory, recursive: false);
            }

            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static Process StartIdleWatchdogProcess(string executablePath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add($"Everywhere.Test.JunctionProbe.{Guid.NewGuid():N}");

        return Process.Start(startInfo) ?? throw new AssertionException($"Failed to start '{executablePath}'.");
    }

    private static void CreateDirectoryJunction(string junctionDirectory, string targetDirectory)
    {
        using var process = Process.Start(
            new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = $"/c mklink /J \"{junctionDirectory}\" \"{targetDirectory}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }) ?? throw new AssertionException("Failed to start cmd.exe to create directory junction.");

        process.WaitForExit(5000);
        if (process.ExitCode != 0)
        {
            throw new AssertionException(
                $"mklink /J failed with exit code {process.ExitCode}: {process.StandardError.ReadToEnd()}");
        }
    }

    private static void TryTerminateProcess(Process? process)
    {
        if (process is null) return;
        try
        {
            if (process.HasExited) return;
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch
        {
            // Best-effort cleanup during test teardown.
        }
        finally
        {
            process.Dispose();
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "VerifyImage")]
    private static extern void VerifyImage(WindowsNamedPipePeerVerifier? _, uint processId, string peerDescription);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "QueryNativeImagePath")]
    private static extern string QueryNativeImagePath(WindowsNamedPipePeerVerifier? _, HANDLE process, string peerDescription);
}
