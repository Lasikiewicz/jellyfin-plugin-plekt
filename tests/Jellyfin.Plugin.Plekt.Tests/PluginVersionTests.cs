using Xunit;

namespace Jellyfin.Plugin.Plekt.Tests;

public class PluginVersionTests
{
    [Fact]
    public void Reports_The_Assembly_Version()
    {
        Assert.Equal("0.1.2.0", PlektWebhookSender.PluginVersion);
        Assert.Equal(typeof(PlektWebhookSender).Assembly.GetName().Version!.ToString(), PlektWebhookSender.PluginVersion);
    }
}
