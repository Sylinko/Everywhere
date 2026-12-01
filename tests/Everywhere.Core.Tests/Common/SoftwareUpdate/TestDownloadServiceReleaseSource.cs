using Everywhere.Common;

namespace Everywhere.Core.Tests.Common.SoftwareUpdate;

// Exercise the real download-service protocol while fixtures supply one platform-compatible asset.
internal sealed class TestDownloadServiceReleaseSource(IHttpClientFactory httpClientFactory) : DownloadServiceReleaseSource(httpClientFactory)
{
    public override string OsIdentifier => "Test";

    protected override UpdateAssetMetadata? SelectAsset(IEnumerable<UpdateAssetMetadata> assets, string versionString)
    {
        return assets.FirstOrDefault();
    }

    protected override string GetDownloadType() => "test";
}