using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Jellyfin.Plugin.Plekt.Tests;

public class EventsControllerTests
{
    private const string ServerId = "69400944d86743929fc9b50650292969";

    private sealed class FakeAuthorizationContext(AuthorizationInfo info) : IAuthorizationContext
    {
        public Task<AuthorizationInfo> GetAuthorizationInfo(HttpContext requestContext) => Task.FromResult(info);

        public Task<AuthorizationInfo> GetAuthorizationInfo(HttpRequest requestContext) => Task.FromResult(info);
    }

    private static PlektEventsController Controller(AuthorizationInfo info, PlektEventFeed feed) =>
        new(new FakeAuthorizationContext(info), feed)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    private static User NewUser(string name) => new(name, "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider", "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider");

    private static Dictionary<string, object?> Payload(Guid userId) => new()
    {
        ["NotificationType"] = "PlaybackStart",
        ["UserId"] = userId.ToString("N"),
    };

    [Fact]
    public async Task Signed_In_User_Reads_Only_Their_Own_Events()
    {
        var alice = NewUser("alice");
        var bob = NewUser("bob");
        var feed = new PlektEventFeed(() => true, () => ServerId);
        feed.Publish(alice.Id, Payload(alice.Id));
        feed.Publish(bob.Id, Payload(bob.Id));

        var result = await Controller(new AuthorizationInfo { User = alice, IsAuthenticated = true }, feed).GetEvents(0, 0);
        var content = Assert.IsType<ContentResult>(result);
        Assert.Equal("application/json", content.ContentType);
        var json = JsonNode.Parse(content.Content!)!;
        var events = json["events"]!.AsArray();
        Assert.Single(events);
        Assert.Equal(1, events[0]!["seq"]!.GetValue<long>());
        Assert.Equal(alice.Id.ToString("N"), events[0]!["payload"]!["UserId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Requests_Without_A_User_Are_Rejected()
    {
        var feed = new PlektEventFeed(() => true, () => ServerId);
        var someone = NewUser("someone");
        feed.Publish(someone.Id, Payload(someone.Id));

        var unauthenticated = await Controller(new AuthorizationInfo { IsAuthenticated = false }, feed).GetEvents(0, 0);
        Assert.IsType<UnauthorizedResult>(unauthenticated);

        var apiKey = await Controller(new AuthorizationInfo { IsAuthenticated = true, IsApiKey = true }, feed).GetEvents(0, 0);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(apiKey).StatusCode);

        var apiKeyWithUser = await Controller(new AuthorizationInfo { IsAuthenticated = true, IsApiKey = true, User = someone }, feed).GetEvents(0, 0);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(apiKeyWithUser).StatusCode);

        var noUser = await Controller(new AuthorizationInfo { IsAuthenticated = true }, feed).GetEvents(0, 0);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(noUser).StatusCode);
    }

    [Fact]
    public async Task Switch_Off_Returns_200_With_Enabled_False()
    {
        var user = NewUser("alice");
        var result = await Controller(new AuthorizationInfo { User = user, IsAuthenticated = true }, new PlektEventFeed(() => false, () => ServerId)).GetEvents(0, 25);
        var json = JsonNode.Parse(Assert.IsType<ContentResult>(result).Content!)!.AsObject();
        Assert.False(json["enabled"]!.GetValue<bool>());
        Assert.Null(json["events"]);
    }

    [Fact]
    public async Task Too_Many_Waiters_Get_429_With_Retry_After()
    {
        var user = NewUser("alice");
        var feed = new PlektEventFeed(() => true, () => ServerId);
        using var cancel = new CancellationTokenSource();
        var waiters = Enumerable.Range(0, PlektEventFeed.MaxWaitersPerUser).Select(_ => feed.ReadAsync(user.Id, 0, 25, cancel.Token)).ToList();
        await Task.Delay(100);

        var controller = Controller(new AuthorizationInfo { User = user, IsAuthenticated = true }, feed);
        var result = await controller.GetEvents(0, 25);
        Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.Equal("5", controller.Response.Headers.RetryAfter.ToString());

        cancel.Cancel();
        foreach (var waiter in waiters) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
    }

    [Fact]
    public void Route_Is_Get_Plekt_Events_With_Default_Authorization()
    {
        var type = typeof(PlektEventsController);
        Assert.Equal("Plekt", type.GetCustomAttribute<RouteAttribute>()!.Template);
        var authorize = type.GetCustomAttribute<AuthorizeAttribute>()!;
        Assert.Null(authorize.Policy);
        Assert.Null(type.GetCustomAttribute<AllowAnonymousAttribute>());
        var get = type.GetMethod(nameof(PlektEventsController.GetEvents))!.GetCustomAttribute<HttpGetAttribute>()!;
        Assert.Equal("Events", get.Template);
    }

    [Fact]
    public void Config_Page_Shows_The_Feed_Setting()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Configuration", "configPage.html"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var html = File.ReadAllText(Path.Combine(dir!.FullName, "Configuration", "configPage.html"));
        Assert.Contains("id=\"EnableUserEventFeed\"", html);
        Assert.Contains("Let users' own Plekt read their playback events", html);
        Assert.Contains("config.EnableUserEventFeed !== false", html);
        Assert.Contains("config.EnableUserEventFeed = document.querySelector('#EnableUserEventFeed').checked", html);
    }
}
