using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyfin.Plugin.Plekt.Tests;

public class WebhookRoutingTests
{
    private const string User = "fcfb73f8-6533-4625-8c70-fb224824253e";
    private const string Primary = "https://plekt.example/api/webhook?token=primary";
    private const string Matched = "https://plekt.example/u/other/api/webhook?token=other";

    [Fact]
    public void Routes_Only_Matching_Additional_User_And_Deduplicates()
    {
        var config = new PluginConfiguration { WebhookUrl = Primary, AdditionalWebhookUrls =
            $"{User}|{Matched}\n{User}|{Matched};{Guid.NewGuid()}|https://example.test/other" };
        var endpoints = PlektWebhookSender.ResolveEndpoints(config, User.Replace("-", "").ToUpperInvariant());
        Assert.Equal(new[] { Primary, Matched }, endpoints.Select(u => u.ToString()));
        Assert.Single(PlektWebhookSender.ResolveEndpoints(config, Guid.NewGuid().ToString()));
        Assert.Single(PlektWebhookSender.ResolveEndpoints(config, null));
    }

    [Fact]
    public void Legacy_Settings_Work_And_Invalid_Destinations_Are_Skipped()
    {
        var config = new PluginConfiguration { PlektUrl = "https://plekt.example/", WebhookSecret = "a+b", AdditionalWebhookUrls = $"{User}|ftp://invalid" };
        Assert.Equal("https://plekt.example/api/webhook?token=a%2Bb", Assert.Single(PlektWebhookSender.ResolveEndpoints(config, User)).ToString());
    }

    [Fact]
    public void CreatePayload_Includes_IndexNumberEnd_Only_When_Present_On_Episode()
    {
        var single = new Episode { Id = Guid.NewGuid(), Name = "Single", ParentIndexNumber = 1, IndexNumber = 3 };
        var singlePayload = PlektWebhookSender.CreatePayload("PlaybackStop", single, Guid.NewGuid(), "tester", "srv-1", new Dictionary<string, object?>());
        var singleItem = (Dictionary<string, object?>)singlePayload["Item"]!;
        Assert.Equal(3, singleItem["IndexNumber"]);
        Assert.False(singleItem.ContainsKey("IndexNumberEnd"));

        var multi = new Episode { Id = Guid.NewGuid(), Name = "Double", ParentIndexNumber = 1, IndexNumber = 3, IndexNumberEnd = 4 };
        var multiPayload = PlektWebhookSender.CreatePayload("PlaybackStop", multi, Guid.NewGuid(), "tester", "srv-1", new Dictionary<string, object?>());
        var multiItem = (Dictionary<string, object?>)multiPayload["Item"]!;
        Assert.Equal(3, multiItem["IndexNumber"]);
        Assert.Equal(4, multiItem["IndexNumberEnd"]);
    }
}
