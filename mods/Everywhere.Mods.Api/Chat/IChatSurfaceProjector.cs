using Avalonia.Controls;

namespace Everywhere.Mods.Api;

/// <summary>
/// Configures projection behavior for <see cref="IChatSurfaceProjector.MountZone"/>.
/// </summary>
/// <param name="MaxItems">Optional maximum number of contributed items realized onto the projected container.</param>
/// <param name="ConfigureControl">Optional per-control styling callback applied after realizing each item.</param>
public sealed record ChatSurfaceProjectionOptions(
    int? MaxItems = null,
    Action<Control, ChatContribution>? ConfigureControl = null);

/// <summary>
/// Projects managed Chat UI zones live onto companion or third-party surface containers
/// (such as compact floating capsule shells).
/// </summary>
public interface IChatSurfaceProjector
{
    /// <summary>
    /// Materializes a live, self-updating projection of a registered zone (such as
    /// <see cref="ChatSlotIds.ComposerTrailing"/> or <see cref="ChatSlotIds.TitleBarExtensions"/>)
    /// into a mod-owned container panel. Disposing the returned handle detaches all realized controls and leases cleanly.
    /// </summary>
    /// <param name="zoneId">Zone identifier to project.</param>
    /// <param name="surfaceContext">Surface context describing the companion shell.</param>
    /// <param name="targetContainer">Destination panel populated and maintained on the UI thread.</param>
    /// <param name="options">Optional projection limits and container-specific control configuration.</param>
    /// <returns>An opaque handle that unmounts the projection and disposes all child leases.</returns>
    IDisposable MountZone(
        string zoneId,
        ChatSurfaceContext surfaceContext,
        Panel targetContainer,
        ChatSurfaceProjectionOptions? options = null);
}
