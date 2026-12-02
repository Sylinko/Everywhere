using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.Loader;
using Avalonia.Threading;
using DynamicData;
using Everywhere.Extensions;

namespace Everywhere.Common;

/// <summary>
/// A reactive scheduler that uses Avalonia's <see cref="Dispatcher"/>.
/// </summary>
public class AvaloniaScheduler : LocalScheduler
{
    /// <summary>
    /// The instance of the <see cref="AvaloniaScheduler"/>.
    /// </summary>
    public static AvaloniaScheduler Instance { get; } = new();

    /// <summary>
    /// Users can schedule actions on the dispatcher thread while being on the correct thread already.
    /// We are optimizing this case by invoking user callback immediately which can lead to stack overflows in certain cases.
    /// To prevent this we are limiting amount of reentrant calls to <see cref="Schedule{TState}"/> before we will
    /// schedule on a dispatcher anyway.
    /// </summary>
    private const int MaxReentrantSchedules = 32;

    private int _reentrancyGuard;

    /// <summary>
    /// Initializes a new instance of the <see cref="AvaloniaScheduler"/> class.
    /// </summary>
    private AvaloniaScheduler()
    {
    }

    /// <inheritdoc/>
    public override IDisposable Schedule<TState>(TState state, TimeSpan dueTime, Func<IScheduler, TState, IDisposable> action)
    {
        IDisposable PostOnDispatcher()
        {
            var composite = new CompositeDisposable(2);

            var cancellation = new CancellationDisposable();

            Dispatcher.UIThread.Post(
                () =>
                {
                    if (!cancellation.Token.IsCancellationRequested)
                    {
                        composite.Add(action(this, state));
                    }
                },
                DispatcherPriority.Background);

            composite.Add(cancellation);

            return composite;
        }

        if (dueTime == TimeSpan.Zero)
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                return PostOnDispatcher();
            }

            if (_reentrancyGuard >= MaxReentrantSchedules)
            {
                return PostOnDispatcher();
            }

            try
            {
                _reentrancyGuard++;

                return action(this, state);
            }
            finally
            {
                _reentrancyGuard--;
            }
        }

        var composite = new CompositeDisposable(2);
        composite.Add(DispatcherTimer.RunOnce(() => composite.Add(action(this, state)), dueTime));
        return composite;
    }
}

public static class AvaloniaSchedulerExtension
{
    private static readonly Lock ReactiveInitGate = new();
    private static int _isReactiveInitialized;

    public static IObservable<TSource> ObserveOnAvaloniaDispatcher<TSource>(this IObservable<TSource> source)
    {
        EnsureReactiveRuntimeInitialized();
        return source.ObserveOn(AvaloniaScheduler.Instance);
    }

    // Warm up System.Reactive and DynamicData static singletons outside any collectible mod's
    // contextual reflection scope and ExecutionContext so the first mod subscribing via
    // ObserveOnAvaloniaDispatcher() (e.g. ModChatPlugin) cannot have its AssemblyLoadContext
    // permanently captured by Rx's internal schedulers or enlightenment providers.
    internal static void EnsureReactiveRuntimeInitialized()
    {
        if (Volatile.Read(ref _isReactiveInitialized) != 0)
        {
            return;
        }

        lock (ReactiveInitGate)
        {
            if (_isReactiveInitialized != 0)
            {
                return;
            }

            using var contextualReflection = AssemblyLoadContext.EnterContextualReflection(null);
            if (ExecutionContext.IsFlowSuppressed())
            {
                WarmUpReactivePipeline();
            }
            else
            {
                using var suppressedFlow = ExecutionContext.SuppressFlow();
                WarmUpReactivePipeline();
            }

            Volatile.Write(ref _isReactiveInitialized, 1);
        }
    }

    private static void WarmUpReactivePipeline()
    {
        using var listWarmup = new SourceList<object>();
        _ = listWarmup.Connect().ObserveOn(AvaloniaScheduler.Instance).BindEx(out var listSubscription);
        listSubscription.Dispose();

        using var cacheWarmup = new SourceCache<object, string>(static _ => string.Empty);
        _ = cacheWarmup.Connect().ObserveOn(AvaloniaScheduler.Instance).BindEx(out var cacheSubscription);
        cacheSubscription.Dispose();
    }
}