using Everywhere.Common;
using Everywhere.Interop;

namespace Everywhere.Windows.Common;

/// <summary>
/// Selects Windows releases using the current platform package layout.
/// </summary>
public sealed class WindowsUpdateReleaseSource(
    IHttpClientFactory httpClientFactory,
    INativeHelper nativeHelper
) : DownloadServiceReleaseSource(httpClientFactory)
{
    /// <inheritdoc />
    public override string OsIdentifier => "Windows-x64";

    /// <inheritdoc />
    protected override UpdateAssetMetadata? SelectAsset(IEnumerable<UpdateAssetMetadata> assets, string versionString)
    {
        var assetNameSuffix = nativeHelper.IsInstalled ? $"-{OsIdentifier}-Setup-v{versionString}.exe" : $"-{OsIdentifier}-v{versionString}.zip";
        return assets.FirstOrDefault(a => a.Name.EndsWith(assetNameSuffix, StringComparison.OrdinalIgnoreCase));
    }

    /// <inheritdoc />
    protected override string GetDownloadType()
    {
        return nativeHelper.IsInstalled ? "setup" : "zip";
    }
}
