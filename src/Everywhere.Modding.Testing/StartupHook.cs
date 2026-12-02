using System.Diagnostics.CodeAnalysis;

/// <summary>
/// CoreCLR startup hook invoked before the test runner discovers or loads test types when running
/// an installed-host mod test project via <c>dotnet test</c>.
/// </summary>
[SuppressMessage("Design", "CA1050:Declare types in namespaces", Justification = "CoreCLR startup hooks must reside in the global namespace.")]
internal sealed class StartupHook
{
    /// <summary>
    /// Initializes isolated directories and installed-host assembly resolution from runtimeconfig host options.
    /// </summary>
    public static void Initialize()
    {
        var hostDirectory = AppContext.GetData(Everywhere.Modding.Testing.HostAssemblyBootstrap.HostDirectoryMetadataKey) as string;
        Everywhere.Modding.Testing.HostAssemblyBootstrap.Initialize(hostDirectory);
    }
}
