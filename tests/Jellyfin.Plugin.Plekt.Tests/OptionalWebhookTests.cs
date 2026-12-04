using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.Plekt.Tests;

public class OptionalWebhookTests
{
    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static string ConfigPage()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Configuration", "configPage.html"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "Configuration", "configPage.html"));
    }

    [Fact]
    public void Config_Page_Does_Not_Require_A_Webhook_Address()
    {
        var input = Regex.Match(ConfigPage(), "<input id=\"WebhookUrl\"[^>]*>").Value;
        Assert.NotEmpty(input);
        Assert.DoesNotMatch(@"\srequired(\s|/|>|=)", input);
        Assert.Contains("Optional.", ConfigPage());
    }

    [Fact]
    public void Empty_Webhook_Settings_Are_Valid_And_Resolve_To_No_Endpoints()
    {
        var config = new PluginConfiguration();
        Assert.Equal(string.Empty, config.WebhookUrl);
        Assert.True(config.EnableUserEventFeed);
        Assert.Empty(PlektWebhookSender.ResolveEndpoints(config, Guid.NewGuid().ToString()));
        Assert.Empty(PlektWebhookSender.ResolveEndpoints(new PluginConfiguration { WebhookUrl = "   " }, null));
    }

    [Fact]
    public void Missing_Webhook_Warning_Is_Logged_Once_Per_Load()
    {
        var logger = new ListLogger();
        var warned = 0;
        for (var i = 0; i < 5; i++) PlektWebhookSender.WarnNoEndpointOnce(ref warned, logger);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("no valid webhook address", entry.Message, StringComparison.Ordinal);

        // A new plugin load starts with a fresh flag and warns again once.
        var nextLoad = 0;
        PlektWebhookSender.WarnNoEndpointOnce(ref nextLoad, logger);
        PlektWebhookSender.WarnNoEndpointOnce(ref nextLoad, logger);
        Assert.Equal(2, logger.Entries.Count);
    }
}
