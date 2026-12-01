namespace Everywhere.Common;

/// <summary>
/// Handles cached package recognition and installer handoff for app-managed updates.
/// </summary>
public interface IPlatformUpdateHandler
{
    /// <summary>
    /// Hands the downloaded package to the platform installer and requests application shutdown.
    /// </summary>
    /// <exception cref="OperationCanceledException">
    /// The handoff was cancelled, for example because the user declined elevation.
    /// </exception>
    Task ExecuteUpdateAsync(string assetPath, CancellationToken cancellationToken);
    
    /// <summary>
    /// Checks if a file from the updates folder matches a platform-specific update package and returns its version.
    /// </summary>
    bool TryParseUpdatePackageVersion(string fileName, out SemanticVersion? version);
}
