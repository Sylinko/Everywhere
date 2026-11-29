namespace Everywhere.Interop;

/// <summary>
/// Integrates platform desktop UI with the application lifetime. All methods run on the UI thread,
/// and the integration lives for the process desktop lifetime without explicit teardown.
/// </summary>
public interface IDesktopIntegration
{
    /// <summary>
    /// Creates desktop UI during App.Initialize, before the platform exports application menus.
    /// Commands that depend on application services must remain disabled until EnableCommands.
    /// </summary>
    void Initialize(App app);

    /// <summary>
    /// Enables application commands after all asynchronous initializers have completed.
    /// </summary>
    void EnableCommands();
}
