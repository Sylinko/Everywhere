using System.Reflection;
using System.Runtime.CompilerServices;
using Everywhere.Modding.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using MonoMod.RuntimeDetour;

namespace Everywhere.Core.Tests.Modding.Fixtures;

/// <summary>
/// Installs a <see cref="Hook"/> against a host-supplied target method and registers it with <see cref="IModContext"/>
/// so unloading or disabling the mod reverts the detour and releases the collectible load context.
/// </summary>
public sealed class CollectibleDetourMod : IMod
{
    /// <inheritdoc />
    public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
    {
        var targetMethod = context.Services.GetRequiredService<Func<MethodInfo>>()();
        var hook = new Hook(targetMethod, (Func<Func<string, string>, string, string>)WrapTarget);
        context.Register(hook);
        return ValueTask.CompletedTask;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string WrapTarget(Func<string, string> orig, string value) => orig(value) + ":hooked";
}

/// <summary>
/// Installs a <see cref="Hook"/> against a host-supplied target method and then throws during initialization
/// so host rollback and collectible cleanup after failed activation can be verified.
/// </summary>
public sealed class CollectibleFailingDetourMod : IMod
{
    /// <inheritdoc />
    public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
    {
        var targetMethod = context.Services.GetRequiredService<Func<MethodInfo>>()();
        var hook = new Hook(targetMethod, (Func<Func<string, string>, string, string>)WrapTarget);
        context.Register(hook);
        throw new InvalidOperationException("Simulated detour initialization failure");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string WrapTarget(Func<string, string> orig, string value) => orig(value) + ":hooked";
}
