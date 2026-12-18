using System.Diagnostics.CodeAnalysis;

namespace Everywhere.Mods.Api;

/// <summary>
/// Provides the global entry point to Everywhere's active standard extension API (<c>everywhere.api</c>).
/// Consumer mods declaring <c>&lt;EverywhereModDependency Include="everywhere.api" /&gt;</c> can access
/// Chat extensibility registries safely across mod load contexts.
/// </summary>
public static class EverywhereApi
{
    /// <summary>
    /// Gets a value indicating whether <c>everywhere.api</c> is currently initialized and active.
    /// </summary>
    public static bool IsActive => Volatile.Read(ref _activeChatApi) is not null;

    /// <summary>
    /// Gets the active Chat extensibility API surface.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <c>everywhere.api</c> has not been initialized yet or has already been unloaded.
    /// </exception>
    public static IChatApi Chat =>
        Volatile.Read(ref _activeChatApi) ??
        throw new InvalidOperationException("everywhere.api is not currently active.");

    private static IChatApi? _activeChatApi;

    /// <summary>
    /// Attempts to retrieve the active Chat extensibility API without throwing when inactive.
    /// </summary>
    /// <param name="chat">Receives the active <see cref="IChatApi"/> instance when available.</param>
    /// <returns><see langword="true"/> when <c>everywhere.api</c> is active; otherwise <see langword="false"/>.</returns>
    public static bool TryGetChat([NotNullWhen(true)] out IChatApi? chat)
    {
        chat = Volatile.Read(ref _activeChatApi);
        return chat is not null;
    }

    internal static void SetActive(IChatApi? chatApi) => Interlocked.Exchange(ref _activeChatApi, chatApi);
}
