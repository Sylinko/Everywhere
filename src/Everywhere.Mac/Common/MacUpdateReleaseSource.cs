using System.Runtime.InteropServices;
using Everywhere.Common;

namespace Everywhere.Mac.Common;

/// <summary>
/// Selects Mac releases using the current platform package layout.
/// </summary>
public sealed class MacUpdateReleaseSource(IHttpClientFactory httpClientFactory) : DownloadServiceReleaseSource(httpClientFactory)
{
    /// <inheritdoc />
    public override string OsIdentifier => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "macOS-arm64" : "macOS-x64";

    /// <inheritdoc />
    protected override UpdateAssetMetadata? SelectAsset(IEnumerable<UpdateAssetMetadata> assets, string versionString)
    {
        var assetNameSuffix = $"-{OsIdentifier}-v{versionString}.pkg";
        return assets.FirstOrDefault(a => a.Name.EndsWith(assetNameSuffix, StringComparison.OrdinalIgnoreCase));
    }

    /// <inheritdoc />
    protected override string GetDownloadType()
    {
        return "pkg";
    }
}
