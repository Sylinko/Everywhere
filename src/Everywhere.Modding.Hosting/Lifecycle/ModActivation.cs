using System.Reflection;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting.Loading;
using Everywhere.Modding.Hosting.Services;

namespace Everywhere.Modding.Hosting.Lifecycle;

/// <summary>
/// Owns one mod instance and retains unfinished callbacks until they can safely complete.
/// </summary>
/// <remarks>
/// Instance disposal stops owned work before registered changes are reversed during hot unload.
/// Process exit joins the same instance-disposal operation and leaves registered changes in place.
/// </remarks>
internal sealed class ModActivation(
    ModDefinition definition,
    ModContext context,
    AssemblyRegistry registry,
    string entryAssemblyName,
    ModServiceBoundary services
)
{
    /// <summary>
    /// Gets or sets whether execution is inside an engine-managed mod callback, including async continuations.
    /// </summary>
    internal static bool IsInCallback
    {
        get => CallbackScope.Value;
        set => CallbackScope.Value = value;
    }

    /// <summary>
    /// Gets the definition associated with this activation.
    /// </summary>
    internal ModDefinition Definition { get; } = definition;

    /// <summary>
    /// Gets whether initialization completed and successful instance disposal has not yet completed.
    /// </summary>
    internal bool IsActive { get; private set; }

    /// <summary>
    /// Marks execution inside engine callbacks, including asynchronous continuations.
    /// </summary>
    private static readonly AsyncLocal<bool> CallbackScope = new();

    /// <summary>
    /// Holds the constructed entry, including when initialization completed with an error.
    /// </summary>
    private IMod? _mod;

    /// <summary>
    /// Retains a callback that may still be executing after the host stopped waiting.
    /// </summary>
    private Task<CallbackOutcome>? _pending;

    /// <summary>
    /// Shares the instance-disposal result between hot retirement and process exit, without retrying
    /// a failed disposer or confusing its result with later registration cleanup.
    /// </summary>
    private Task<CallbackOutcome>? _disposalTask;

    /// <summary>
    /// Constructs and initializes the entry on a worker thread with contextual resolution.
    /// </summary>
    internal async Task<CallbackResult> InitializeAsync(TimeSpan timeout)
    {
        var result = await RunAsync(
                async () =>
                {
                    var assembly = registry.GetAssembly(entryAssemblyName);
                    var type = assembly.GetType(Definition.Entry.Type, throwOnError: true) ??
                        throw new InvalidOperationException("Entry type was not found.");

                    if (!typeof(IMod).IsAssignableFrom(type) ||
                        type.IsAbstract ||
                        type.ContainsGenericParameters ||
                        !type.IsVisible ||
                        type.GetConstructor(Type.EmptyTypes) is null)
                    {
                        throw new InvalidOperationException("The entry must be a public, concrete IMod with a public parameterless constructor.");
                    }

                    _mod = (IMod?)Activator.CreateInstance(type) ??
                        throw new InvalidOperationException("The mod constructor did not return an instance.");

                    Directory.CreateDirectory(context.DataDirectory);
                    await _mod.InitializeAsync(context, context.Stopping);
                },
                timeout)
            .ConfigureAwait(false);

        IsActive = result is { IsCompleted: true, Error: null };
        return result;
    }

    /// <summary>
    /// Signals stopping and awaits optional instance disposal before reversing registered changes.
    /// An incomplete callback prevents concurrent cleanup and leaves ownership retained for restart.
    /// </summary>
    internal async Task<CallbackResult> StopAsync(TimeSpan timeout)
    {
        if (_pending is not null)
        {
            return new CallbackResult(false, "A lifecycle operation is still running.");
        }

        _pending = _disposalTask ??= InvokeAsync(() => DisposeInstanceAsync(null, ModStopReason.Unload));
        var result = await WaitForCallbackAsync(_pending, timeout).ConfigureAwait(false);

        if (!result.IsCompleted || result.Error is not null) return result;

        IsActive = false;

        result = await RunAsync(
                async () =>
                {
                    await context.CleanupAsync().ConfigureAwait(false);
                    await services.DisposeAsync().ConfigureAwait(false);
                },
                timeout)
            .ConfigureAwait(false);

        if (result is { IsCompleted: true, Error: null })
        {
            _mod = null;
        }

        return result;
    }

    /// <summary>
    /// Signals pending initialization to stop, then waits before disposing its instance. An existing
    /// disposal is joined instead of retried; registration cleanup is never started by process exit.
    /// </summary>
    internal async Task<CallbackResult> DisposeForExitAsync()
    {
        if (_disposalTask is null)
        {
            var initialization = _pending;
            _disposalTask = InvokeAsync(() => DisposeInstanceAsync(initialization, ModStopReason.Exit));
        }
        else if (_pending is { } pending)
        {
            await pending.ConfigureAwait(false);
        }

        var outcome = await _disposalTask.ConfigureAwait(false);
        _pending = null;
        if (outcome.Error is null) IsActive = false;

        return new CallbackResult(true, outcome.Error, outcome.FailureKind);
    }

    /// <summary>
    /// Classifies an exception caught at a mod activation or callback boundary into a host-owned
    /// failure kind without retaining the exception instance across assembly load contexts.
    /// </summary>
    internal static CallbackFailureKind ClassifyFailure(Exception exception)
    {
        while (true)
        {
            var inner = exception switch
            {
                TargetInvocationException { InnerException: { } tieInner } => tieInner,
                TypeInitializationException { InnerException: { } typeInitInner } => typeInitInner,
                AggregateException { InnerExceptions.Count: 1 } aggregate => aggregate.InnerExceptions[0],
                _ => null
            };

            if (inner is null) break;

            exception = inner;
        }

        return exception switch
        {
            MissingMemberException => CallbackFailureKind.BinaryIncompatibility,
            MethodAccessException => CallbackFailureKind.BinaryIncompatibility,
            FieldAccessException => CallbackFailureKind.BinaryIncompatibility,
            BadImageFormatException => CallbackFailureKind.BinaryIncompatibility,
            // DllNotFoundException and EntryPointNotFoundException inherit from TypeLoadException
            // and represent native P/Invoke issues rather than managed host ABI incompatibility.
            TypeLoadException and not DllNotFoundException and not EntryPointNotFoundException =>
                CallbackFailureKind.BinaryIncompatibility,
            _ => CallbackFailureKind.General
        };
    }

    /// <summary>
    /// Closes registration and signals stopping before disposing the entry. Like asynchronous MSDI
    /// disposal, prefer IAsyncDisposable and call exactly one interface; failure is not a reason to
    /// fall back to IDisposable. Pending initialization is canceled before it is joined, but entry
    /// disposal never overlaps it. A throwing cancellation callback must not skip entry disposal.
    /// </summary>
    private async Task DisposeInstanceAsync(Task<CallbackOutcome>? initialization, ModStopReason reason)
    {
        try
        {
            context.BeginStopping(reason);
        }
        finally
        {
            if (initialization is not null) await initialization.ConfigureAwait(false);

            switch (_mod)
            {
                // ReSharper disable once SuspiciousTypeConversion.Global
                case IAsyncDisposable asyncDisposable:
                {
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                }
                // ReSharper disable once SuspiciousTypeConversion.Global
                case IDisposable disposable:
                {
                    disposable.Dispose();
                    break;
                }
            }

            if (reason == ModStopReason.Exit)
            {
                await services.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Observes exceptions inside the worker and returns host-owned diagnostic text and classification,
    /// preventing faulted tasks from retaining mod exception objects across collectible ALC boundaries.
    /// </summary>
    private Task<CallbackOutcome> InvokeAsync(Func<Task> callback)
    {
        return Task.Run(async () =>
        {
            CallbackScope.Value = true;

            try
            {
                using var scope = registry.EnterScope(entryAssemblyName);
                await callback();
                return new CallbackOutcome(null, CallbackFailureKind.None);
            }
            catch (Exception exception)
            {
                return new CallbackOutcome(exception.ToString(), ClassifyFailure(exception));
            }
            finally
            {
                CallbackScope.Value = false;
            }
        });
    }

    /// <summary>
    /// Runs one callback with a bounded wait while retaining unfinished execution and ownership.
    /// </summary>
    private Task<CallbackResult> RunAsync(Func<Task> callback, TimeSpan timeout)
    {
        _pending = InvokeAsync(callback);
        return WaitForCallbackAsync(_pending, timeout);
    }

    /// <summary>
    /// Observes completion without aborting mod code when the hot-unload waiting limit expires.
    /// </summary>
    private async Task<CallbackResult> WaitForCallbackAsync(Task<CallbackOutcome> pending, TimeSpan timeout)
    {
        try
        {
            var outcome = await pending.WaitAsync(timeout).ConfigureAwait(false);
            _pending = null;
            return new CallbackResult(true, outcome.Error, outcome.FailureKind);
        }
        catch (TimeoutException)
        {
            return new CallbackResult(false, "The callback exceeded the host timeout; its execution was not aborted.");
        }
    }

    /// <summary>
    /// Classifies why a mod callback or activation step failed without carrying exception instances.
    /// </summary>
    internal enum CallbackFailureKind
    {
        None,
        General,
        BinaryIncompatibility
    }

    /// <summary>
    /// Separates observed completion from success without carrying an exception object across ownership boundaries.
    /// </summary>
    internal sealed record CallbackResult
    {
        /// <summary>
        /// Gets whether the callback has stopped executing.
        /// </summary>
        internal bool IsCompleted { get; }

        /// <summary>
        /// Gets diagnostic text when execution failed or timed out.
        /// </summary>
        internal string? Error { get; }

        /// <summary>
        /// Gets the host classification for the observed callback failure, if any.
        /// </summary>
        internal CallbackFailureKind FailureKind { get; }

        /// <summary>
        /// Records one observed callback result.
        /// </summary>
        internal CallbackResult(
            bool isCompleted,
            string? error,
            CallbackFailureKind failureKind = CallbackFailureKind.None)
        {
            IsCompleted = isCompleted;
            Error = error;
            FailureKind = failureKind;
        }
    }

    private readonly record struct CallbackOutcome(string? Error, CallbackFailureKind FailureKind);
}
