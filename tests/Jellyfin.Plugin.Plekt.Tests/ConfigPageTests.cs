using System.IO;
using Xunit;

namespace Jellyfin.Plugin.Plekt.Tests;

public class ConfigPageTests
{
    [Fact]
    public void Config_Page_Has_No_Dollar_Brace_Placeholders()
    {
        // Jellyfin's page loader treats dollar-brace text in plugin pages as translation keys,
        // so a JavaScript template literal there silently becomes the literal expression text.
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Configuration", "configPage.html")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var html = File.ReadAllText(Path.Combine(dir!.FullName, "Configuration", "configPage.html"));
        Assert.DoesNotContain("$" + "{", html);
    }
}
