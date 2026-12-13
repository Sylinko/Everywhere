using System.Buffers;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Everywhere.ProcessIsolation.Rpc;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;

namespace Everywhere.Windows.ProcessIsolation;

/// <summary>Validates that a Windows named-pipe peer is executing the same application image as the current process.</summary>
internal sealed class WindowsNamedPipePeerVerifier : INamedPipePeerVerifier
{
    private const int StackImagePathBufferLength = 512;
    private const int MaximumImagePathLength = 32768;

    public static WindowsNamedPipePeerVerifier Instance { get; } = new();

    private WindowsNamedPipePeerVerifier()
    {
    }

    /// <inheritdoc />
    public void VerifyClient(NamedPipeServerStream stream)
    {
        if (!PInvoke.GetNamedPipeClientProcessId(stream.SafePipeHandle, out var processId))
        {
            throw CreateProtocolException("client", Marshal.GetLastPInvokeError());
        }

        VerifyImage(processId, "client");
    }

    /// <inheritdoc />
    public void VerifyServer(NamedPipeClientStream stream)
    {
        if (!PInvoke.GetNamedPipeServerProcessId(stream.SafePipeHandle, out var processId))
        {
            throw CreateProtocolException("server", Marshal.GetLastPInvokeError());
        }

        VerifyImage(processId, "server");
    }

    private static void VerifyImage(uint processId, string peerDescription)
    {
        var processHandle = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        using var peerProcess = new SafeProcessHandle(processHandle, ownsHandle: true);
        if (peerProcess.IsInvalid)
        {
            throw CreateProtocolException(peerDescription, Marshal.GetLastPInvokeError());
        }

        var hasHandleReference = false;
        string actualPath;
        try
        {
            peerProcess.DangerousAddRef(ref hasHandleReference);
            actualPath = QueryNativeImagePath(new HANDLE(peerProcess.DangerousGetHandle()), peerDescription);
        }
        finally
        {
            if (hasHandleReference)
            {
                peerProcess.DangerousRelease();
            }
        }

        // Query both processes via the kernel's native image path so canonical binaries match across NTFS junctions/symlinks
        // (such as Scoop's "current" junction), per-session drive mappings across elevation, and avoids junction TOCTOU.
        var expectedPath = QueryNativeImagePath(PInvoke.GetCurrentProcess(), "current");
        if (!string.Equals(expectedPath, actualPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new RpcProtocolException($"The named-pipe {peerDescription} is not running the expected application image.");
        }
    }

    private static unsafe string QueryNativeImagePath(HANDLE process, string peerDescription)
    {
        var stackBuffer = stackalloc char[StackImagePathBufferLength];
        var length = (uint)StackImagePathBufferLength;
        if (PInvoke.QueryFullProcessImageName(
                process,
                PROCESS_NAME_FORMAT.PROCESS_NAME_NATIVE,
                new PWSTR(stackBuffer),
                &length))
        {
            return length > 0 ?
                new string(stackBuffer, 0, checked((int)length)) :
                throw CreateProtocolException(peerDescription, Marshal.GetLastPInvokeError());
        }

        var error = Marshal.GetLastPInvokeError();
        if (error != (int)WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER)
        {
            throw CreateProtocolException(peerDescription, error);
        }

        var rentedBuffer = ArrayPool<char>.Shared.Rent(MaximumImagePathLength);
        try
        {
            length = (uint)rentedBuffer.Length;
            fixed (char* bufferPointer = rentedBuffer)
            {
                if (!PInvoke.QueryFullProcessImageName(
                        process,
                        PROCESS_NAME_FORMAT.PROCESS_NAME_NATIVE,
                        new PWSTR(bufferPointer),
                        &length) ||
                    length == 0)
                {
                    throw CreateProtocolException(peerDescription, Marshal.GetLastPInvokeError());
                }
            }

            return new string(rentedBuffer, 0, checked((int)length));
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rentedBuffer);
        }
    }

    private static RpcProtocolException CreateProtocolException(string peerDescription, int error) =>
        new($"The named-pipe {peerDescription} identity could not be verified: {new Win32Exception(error).Message}");
}