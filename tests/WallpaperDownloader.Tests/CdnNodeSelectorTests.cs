using System.Net;
using WallpaperDownloader.Core.Services;
using CDN = SteamKit2.CDN;

namespace WallpaperDownloader.Tests;

public sealed class CdnNodeSelectorTests
{
    [Fact]
    public void Selector_CoolsFailedNodeAndRecoversAfterSuccess()
    {
        CDN.Server first = new DnsEndPoint("first.example", 443);
        CDN.Server second = new DnsEndPoint("second.example", 443);
        var selector = new CdnNodeSelector();

        Assert.Same(first, selector.Select([first, second]));
        selector.RecordFailure(first);
        Assert.Same(second, selector.Select([first, second]));

        selector.RecordSuccess(first, TimeSpan.FromMilliseconds(10), 10_000_000);
        Assert.Same(first, selector.Select([first, second]));
    }
}
