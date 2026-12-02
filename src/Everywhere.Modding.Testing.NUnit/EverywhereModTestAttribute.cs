using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;
using NUnit.Framework.Internal.Commands;

namespace Everywhere.Modding.Testing;

/// <summary>
/// Marks an NUnit test method to execute inside an isolated headless <see cref="ModTestHost"/>
/// with staged mods loaded and Avalonia UI thread dispatch enabled.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class EverywhereModTestAttribute : TestAttribute, IWrapTestMethod
{
    /// <summary>
    /// Gets whether the test method should execute on Avalonia's headless UI dispatcher thread. Defaults to <c>true</c>.
    /// </summary>
    public bool RunOnUIThread { get; init; } = true;

    /// <summary>
    /// Gets whether built-in mods should be skipped so only staged or explicit dev mods load. Defaults to <c>true</c>.
    /// </summary>
    public bool OnlyDevMods { get; init; } = true;

    /// <summary>
    /// Gets whether the test should still run if a requested dev mod fails to load or activate.
    /// </summary>
    public bool AllowModLoadFailure { get; init; }

    /// <summary>
    /// Gets whether staged or explicit dev mods should be loaded automatically during host startup.
    /// Set to <c>false</c> when a test needs to seed per-mod data files or batch-import dependent mods before activation.
    /// Defaults to <c>true</c>.
    /// </summary>
    public bool AutoLoadStagedMods { get; init; } = true;

    /// <summary>
    /// Gets optional explicit mod archive or directory paths overriding assembly-metadata staged mods.
    /// </summary>
    public string[]? DevModPaths { get; init; }

    /// <inheritdoc />
    public TestCommand Wrap(TestCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return new EverywhereModTestCommand(command, this);
    }

    private sealed class EverywhereModTestCommand(TestCommand innerCommand, EverywhereModTestAttribute attribute)
        : DelegatingTestCommand(innerCommand)
    {
        public override TestResult Execute(TestExecutionContext context)
        {
            var testAssembly = innerCommand.Test.Method?.TypeInfo.Assembly ?? Assembly.GetCallingAssembly();

            // Register installed-host assembly/native resolvers before JIT loads Everywhere.Core or Avalonia types.
            HostAssemblyBootstrap.EnsureInitializedFromAssembly(testAssembly);
            return EverywhereModTestCommandExecutor.Execute(innerCommand, context, testAssembly, attribute);
        }
    }

    private static class EverywhereModTestCommandExecutor
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static TestResult Execute(
            TestCommand innerCommand,
            TestExecutionContext context,
            Assembly testAssembly,
            EverywhereModTestAttribute attribute
        )
        {
            var options = new ModTestHostOptions
            {
                DevModPaths = attribute.DevModPaths ?? [],
                IsOnlyDevMods = attribute.OnlyDevMods,
                ShouldAutoLoadStagedMods = attribute.AutoLoadStagedMods,
                ShouldAllowModLoadFailure = attribute.AllowModLoadFailure,
                TestAssembly = testAssembly
            };

            var host = Task.Run(() => ModTestHost.CreateAsync(options)).GetAwaiter().GetResult();
            Exception? unhandledUiException = null;
            DispatcherUnhandledExceptionEventHandler unhandledHandler = (_, e) =>
            {
                e.Handled = true;
                unhandledUiException ??= e.Exception;
            };

            Dispatcher.UIThread.UnhandledException += unhandledHandler;
            try
            {
                if (attribute.RunOnUIThread)
                {
                    if (innerCommand is TestMethodCommand testMethodCommand)
                    {
                        host.InvokeOnUIThreadAsync(() => RunTestMethodAsync(testMethodCommand, context, host))
                            .GetAwaiter()
                            .GetResult();
                    }
                    else
                    {
                        host.InvokeOnUIThreadAsync(
                                () =>
                                {
                                    using (ModTestHost.EnterScope(host))
                                    {
                                        RunInnerCommand(innerCommand, context);
                                    }
                                })
                            .GetAwaiter()
                            .GetResult();
                    }
                }
                else
                {
                    using (ModTestHost.EnterScope(host))
                    {
                        RunInnerCommand(innerCommand, context);
                    }
                }

                host.DrainUIAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                context.CurrentResult.RecordException(ex);
            }
            finally
            {
                Dispatcher.UIThread.UnhandledException -= unhandledHandler;
                Task.Run(() => host.DisposeAsync().AsTask()).GetAwaiter().GetResult();
            }

            if (unhandledUiException is not null && context.CurrentResult.ResultState.Status != TestStatus.Failed)
            {
                context.CurrentResult.RecordException(unhandledUiException);
            }

            return context.CurrentResult;
        }

        private static async Task RunTestMethodAsync(
            TestMethodCommand testMethodCommand,
            TestExecutionContext context,
            IModTestContext host
        )
        {
            using (ModTestHost.EnterScope(host))
            {
                try
                {
                    var method = testMethodCommand.Test.Method
                        ?? throw new InvalidOperationException("Test method metadata is unavailable.");
                    var result = method.Invoke(context.TestObject, testMethodCommand.Test.Arguments);
                    if (result is Task task)
                    {
                        await task;
                    }
                    else if (result is ValueTask valueTask)
                    {
                        await valueTask;
                    }

                    if (context.CurrentResult.ResultState.Status == TestStatus.Inconclusive ||
                        context.CurrentResult.AssertionResults.Count == 0 && context.CurrentResult.ResultState == ResultState.Inconclusive)
                    {
                        context.CurrentResult.SetResult(ResultState.Success);
                    }
                }
                catch (TargetInvocationException ex) when (ex.InnerException is not null)
                {
                    context.CurrentResult.RecordException(ex.InnerException);
                }
                catch (Exception ex)
                {
                    context.CurrentResult.RecordException(ex);
                }
            }
        }

        private static void RunInnerCommand(TestCommand innerCommand, TestExecutionContext context)
        {
            try
            {
                innerCommand.Execute(context);
            }
            catch (Exception ex)
            {
                context.CurrentResult.RecordException(ex);
            }
        }
    }
}
