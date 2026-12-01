using System.Net;
using System.Reflection;
using System.Text.Json;
using Everywhere.Common;
using Everywhere.Interop;
using Everywhere.Windows.Common;

namespace Everywhere.Windows.Tests.Common;

[Platform("Win")]
public sealed class WindowsUpdateReleaseSourceTests
{
    [TestCase(true, "Everywhere-Windows-x64-Setup-v99.0.0.exe", "setup")]
    [TestCase(false, "Everywhere-Windows-x64-v99.0.0.zip", "zip")]
    public async Task Release_WhenInstallationLayoutDiffers_SelectsItsExistingPackage(bool isInstalled, string expectedName, string downloadType)
    {
        var nativeHelper = DispatchProxy.Create<INativeHelper, InstallationLayoutProxy>();
        ((InstallationLayoutProxy)nativeHelper).IsInstalled = isInstalled;
        using var factory = new ReleaseClientFactory();
        var source = new WindowsUpdateReleaseSource(factory, nativeHelper);

        var release = await source.GetReleaseAsync(UpdateChannel.Stable, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(release.Asset.Name, Is.EqualTo(expectedName));
            Assert.That(release.Asset.ProxyDownloadUrl,
                Is.EqualTo($"https://download.sylinko.com/download?product=everywhere&os=Windows-x64&channel=Stable&type={downloadType}&version=v99.0.0"));
            Assert.That(release.Asset.DirectDownloadUrl,
                Is.EqualTo($"https://github.com/Sylinko/Everywhere/releases/download/v99.0.0/{expectedName}"));
        }
    }

    /// <summary>
    /// Supplies only the installation-layout property consumed by release selection.
    /// DispatchProxy requires a non-sealed base class with a public constructor.
    /// </summary>
    public class InstallationLayoutProxy : DispatchProxy
    {
        public bool IsInstalled { get; set; }

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_IsInstalled") return IsInstalled;
            throw new NotSupportedException(targetMethod?.Name);
        }
    }

    private sealed class ReleaseClientFactory : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var names = new[]
            {
                "Everywhere-macOS-x64-v99.0.0.pkg",
                "Everywhere-Windows-x64-Setup-v99.0.0.exe",
                "Everywhere-Windows-x64-v99.0.0.zip"
            };
            var json = JsonSerializer.Serialize(new
            {
                tag_name = "v99.0.0",
                published_at = "2026-10-29T00:00:00Z",
                assets = names.Select(name => new { name, digest = "digest", size = 123 }).ToArray()
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}