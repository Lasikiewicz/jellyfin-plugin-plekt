using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.Plekt.Tests;

public class EventFeedTests
{
    private static readonly Guid Alice = Guid.Parse("fcfb73f8-6533-4625-8c70-fb224824253e");
    private static readonly Guid Bob = Guid.Parse("0b6c1a3e-2c43-4a3b-9a4e-6f0d2b7c1e55");
    private const string ServerId = "69400944d86743929fc9b50650292969";

    private static PlektEventFeed Feed(Func<bool>? enabled = null, Func<DateTimeOffset>? clock = null) =>
        new(enabled ?? (() => true), () => ServerId, clock);

    private static Dictionary<string, object?> Payload(string type, Guid user, string name = "Alice") =>
        PlektWebhookSender.CreatePayload(type, SampleMovie(), user, name, ServerId, new Dictionary<string, object?>
        {
            ["Version"] = 1,
            ["ServerId"] = ServerId,
            ["ItemId"] = "121fa7407ba8baacde82f1859349fd4d",
            ["LibraryId"] = "f137a2dd21bbc1b99aa5c0f6bf02a805",
            ["LibraryIds"] = new[] { "f137a2dd21bbc1b99aa5c0f6bf02a805" },
            ["LibraryName"] = "Movies",
            ["CollectionType"] = "movies",
            ["ResolutionStatus"] = "resolved",
        });

    private static Movie SampleMovie() => new()
    {
        Id = Guid.Parse("121fa740-7ba8-baac-de82-f1859349fd4d"),
        ParentId = Guid.Parse("7adb9568-5a6f-4798-a707-dcd8e2e22b9d"),
        Name = "Amélie",
        ProductionYear = 2001,
        ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "194" },
    };

    [Fact]
    public async Task Returns_Only_The_Callers_Events_In_Seq_Order()
    {
        var feed = Feed();
        feed.Publish(Alice, Payload("PlaybackStart", Alice));
        feed.Publish(Bob, Payload("PlaybackStart", Bob, "Bob"));
        feed.Publish(Alice, Payload("PlaybackStop", Alice));

        var alice = (await feed.ReadAsync(Alice, 0, 0, default))!;
        Assert.True(alice.Enabled);
        Assert.Equal(3, alice.LatestSeq);
        Assert.Equal(new long[] { 1, 3 }, alice.Events!.Select(e => e.Seq));
        Assert.All(alice.Events!, e => Assert.Equal(Alice.ToString("N"), e.Payload.GetProperty("UserId").GetString()));
        Assert.Equal("PlaybackStop", alice.Events![1].Payload.GetProperty("NotificationType").GetString());

        var bob = (await feed.ReadAsync(Bob, 0, 0, default))!;
        Assert.Equal(new long[] { 2 }, bob.Events!.Select(e => e.Seq));

        var afterFirst = (await feed.ReadAsync(Alice, 1, 0, default))!;
        Assert.Equal(new long[] { 3 }, afterFirst.Events!.Select(e => e.Seq));
        Assert.Empty((await feed.ReadAsync(Alice, 3, 0, default))!.Events!);
        Assert.Empty((await feed.ReadAsync(Guid.NewGuid(), 0, 0, default))!.Events!);
    }

    [Fact]
    public async Task Switch_Off_Returns_Enabled_False_And_Buffers_Nothing()
    {
        var enabled = false;
        var feed = Feed(() => enabled);
        feed.Publish(Alice, Payload("PlaybackStart", Alice));

        var off = (await feed.ReadAsync(Alice, 0, 0, default))!;
        Assert.False(off.Enabled);
        Assert.Null(off.Events);
        var json = JsonNode.Parse(PlektEventFeed.Serialize(off))!.AsObject();
        Assert.Equal(new[] { "enabled", "pluginVersion", "serverId" }, json.Select(p => p.Key));
        Assert.False(json["enabled"]!.GetValue<bool>());
        Assert.Equal(ServerId, json["serverId"]!.GetValue<string>());

        enabled = true;
        var on = (await feed.ReadAsync(Alice, 0, 0, default))!;
        Assert.Empty(on.Events!);
        Assert.Equal(0, on.LatestSeq);
    }

    [Fact]
    public async Task Turning_The_Switch_Off_Drops_Buffered_Events()
    {
        var enabled = true;
        var feed = Feed(() => enabled);
        feed.Publish(Alice, Payload("PlaybackStart", Alice));
        enabled = false;
        await feed.ReadAsync(Alice, 0, 0, default);
        enabled = true;
        Assert.Empty((await feed.ReadAsync(Alice, 0, 0, default))!.Events!);
    }

    [Fact]
    public async Task Keeps_At_Most_200_Events_Per_User_And_Reports_The_Gap()
    {
        var feed = Feed();
        for (var i = 0; i < 205; i++) feed.Publish(Alice, Payload("PlaybackProgress", Alice));
        feed.Publish(Bob, Payload("PlaybackStart", Bob, "Bob"));

        var all = (await feed.ReadAsync(Alice, 0, 0, default))!;
        Assert.Equal(PlektEventFeed.MaxEventsPerUser, all.Events!.Count);
        Assert.Equal(6, all.Events![0].Seq);
        Assert.Equal(205, all.Events![^1].Seq);
        Assert.True(all.Gap);

        var caughtUp = (await feed.ReadAsync(Alice, 5, 0, default))!;
        Assert.False(caughtUp.Gap);
        Assert.Single((await feed.ReadAsync(Bob, 0, 0, default))!.Events!);
    }

    [Fact]
    public async Task Drops_Events_Older_Than_15_Minutes()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var feed = Feed(clock: () => now);
        feed.Publish(Alice, Payload("PlaybackStart", Alice));
        now = now.AddMinutes(10);
        feed.Publish(Alice, Payload("PlaybackProgress", Alice));
        now = now.AddMinutes(5).AddSeconds(1);

        var response = (await feed.ReadAsync(Alice, 0, 0, default))!;
        Assert.Equal(new long[] { 2 }, response.Events!.Select(e => e.Seq));
        Assert.True(response.Gap);

        now = now.AddMinutes(15);
        response = (await feed.ReadAsync(Alice, 0, 0, default))!;
        Assert.Empty(response.Events!);
        Assert.Equal(2, response.LatestSeq);
    }

    [Fact]
    public async Task Cursor_From_Another_Boot_Returns_Everything_Buffered()
    {
        var feed = Feed();
        feed.Publish(Alice, Payload("PlaybackStart", Alice));
        feed.Publish(Alice, Payload("PlaybackStop", Alice));
        var response = (await feed.ReadAsync(Alice, 9000, 0, default))!;
        Assert.Equal(new long[] { 1, 2 }, response.Events!.Select(e => e.Seq));
        Assert.True(response.Gap);
    }

    [Fact]
    public async Task BootId_Is_Stable_Per_Load_And_Random_Across_Loads()
    {
        var feed = Feed();
        var first = (await feed.ReadAsync(Alice, 0, 0, default))!.BootId;
        feed.Publish(Alice, Payload("PlaybackStart", Alice));
        Assert.Equal(first, (await feed.ReadAsync(Alice, 0, 0, default))!.BootId);
        Assert.Equal(feed.BootId, first);
        Assert.Matches("^[0-9a-f]{32}$", first);
        Assert.NotEqual(first, Feed().BootId);
    }

    [Fact]
    public async Task Long_Poll_Wakes_On_The_Callers_Next_Event()
    {
        var feed = Feed();
        var stopwatch = Stopwatch.StartNew();
        var read = feed.ReadAsync(Alice, 0, 20, default);
        await Task.Delay(200);
        Assert.False(read.IsCompleted);

        // Another user's event does not end the wait.
        feed.Publish(Bob, Payload("PlaybackStart", Bob, "Bob"));
        await Task.Delay(200);
        Assert.False(read.IsCompleted);

        feed.Publish(Alice, Payload("PlaybackStart", Alice));
        var response = (await read.WaitAsync(TimeSpan.FromSeconds(5)))!;
        Assert.Equal(new long[] { 2 }, response.Events!.Select(e => e.Seq));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Long_Poll_Times_Out_With_An_Empty_List()
    {
        var feed = Feed();
        var stopwatch = Stopwatch.StartNew();
        var response = (await feed.ReadAsync(Alice, 0, 1, default))!;
        Assert.Empty(response.Events!);
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(900));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Long_Poll_Returns_At_Once_When_Events_Exist_And_Honors_Cancellation()
    {
        var feed = Feed();
        feed.Publish(Alice, Payload("PlaybackStart", Alice));
        var stopwatch = Stopwatch.StartNew();
        Assert.Single((await feed.ReadAsync(Alice, 0, 25, default))!.Events!);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1));

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => feed.ReadAsync(Alice, 1, 25, cancel.Token));

        // The cancelled waiter released its slot.
        for (var i = 0; i < PlektEventFeed.MaxWaitersPerUser; i++)
        {
            using var c = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => feed.ReadAsync(Alice, 1, 25, c.Token));
        }
    }

    [Fact]
    public async Task Too_Many_Waiters_For_One_User_Are_Refused()
    {
        var feed = Feed();
        using var cancel = new CancellationTokenSource();
        var waiters = Enumerable.Range(0, PlektEventFeed.MaxWaitersPerUser)
            .Select(_ => feed.ReadAsync(Alice, 0, 25, cancel.Token)).ToList();
        await Task.Delay(100);
        Assert.Null(await feed.ReadAsync(Alice, 0, 25, default));
        Assert.NotNull(await feed.ReadAsync(Alice, 0, 0, default));
        Assert.NotNull(await feed.ReadAsync(Bob, 0, 1, default));
        cancel.Cancel();
        foreach (var waiter in waiters) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
    }

    [Fact]
    public async Task Wait_Is_Clamped_To_25_Seconds_And_Negative_Means_Immediate()
    {
        var feed = Feed();
        var stopwatch = Stopwatch.StartNew();
        Assert.Empty((await feed.ReadAsync(Alice, 0, -5, default))!.Events!);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1));
        Assert.Equal(25, PlektEventFeed.MaxWaitSeconds);
    }

    [Fact]
    public async Task Payload_Is_Identical_To_The_Webhook_Body()
    {
        var payload = Payload("PlaybackStart", Alice);
        payload["PlaybackPositionTicks"] = 12345L;
        payload["DeviceName"] = "Living room";

        // This is exactly how PlektWebhookSender.PostAsync builds the webhook request body.
        using var webhookBody = JsonContent.Create(payload, options: PlektWebhookSender.JsonOptions);
        var webhookJson = await webhookBody.ReadAsStringAsync();

        var feed = Feed();
        feed.Publish(Alice, payload);
        var response = (await feed.ReadAsync(Alice, 0, 0, default))!;
        var responseJson = PlektEventFeed.Serialize(response);

        // The webhook body appears byte for byte as the event's payload.
        Assert.Contains("\"payload\":" + webhookJson + "}", responseJson, StringComparison.Ordinal);
        var feedJson = response.Events![0].Payload.GetRawText();
        Assert.Equal(webhookJson, feedJson);
        var node = JsonNode.Parse(feedJson)!;
        Assert.Equal(ServerId, node["ServerId"]!.GetValue<string>());
        Assert.Equal(PlektWebhookSender.PluginVersion, node["PluginVersion"]!.GetValue<string>());
        Assert.Equal("resolved", node["LibraryContext"]!["ResolutionStatus"]!.GetValue<string>());
        Assert.DoesNotContain("token", PlektEventFeed.Serialize(response), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Response_Has_The_Contract_Field_Names()
    {
        var feed = Feed();
        feed.Publish(Alice, Payload("PlaybackStart", Alice));
        var json = JsonNode.Parse(PlektEventFeed.Serialize((await feed.ReadAsync(Alice, 0, 0, default))!))!.AsObject();
        Assert.Equal(new[] { "enabled", "pluginVersion", "serverId", "bootId", "latestSeq", "gap", "events" }, json.Select(p => p.Key));
        var item = json["events"]![0]!.AsObject();
        Assert.Equal(new[] { "seq", "payload" }, item.Select(p => p.Key));
        Assert.Equal(JsonValueKind.Object, JsonSerializer.SerializeToElement(item["payload"]).ValueKind);
    }

    [Fact]
    public async Task LatestSeq_Is_The_Callers_Own_And_Reveals_Nothing_About_Others()
    {
        var feed = Feed();
        Assert.Equal(0, (await feed.ReadAsync(Alice, 0, 0, default))!.LatestSeq);
        feed.Publish(Alice, Payload("PlaybackStart", Alice));
        for (var i = 0; i < 5; i++) feed.Publish(Bob, Payload("PlaybackProgress", Bob, "Bob"));

        var alice = (await feed.ReadAsync(Alice, 1, 0, default))!;
        Assert.Equal(1, alice.LatestSeq);
        Assert.Empty(alice.Events!);
        Assert.False(alice.Gap);
        Assert.Equal(6, (await feed.ReadAsync(Bob, 0, 0, default))!.LatestSeq);
        Assert.Equal(0, (await feed.ReadAsync(Guid.NewGuid(), 0, 0, default))!.LatestSeq);

        // A cursor past the caller's own latest number is treated as coming from an earlier boot.
        var ahead = (await feed.ReadAsync(Alice, 6, 0, default))!;
        Assert.True(ahead.Gap);
        Assert.Equal(new long[] { 1 }, ahead.Events!.Select(e => e.Seq));
    }

    [Fact]
    public async Task LatestSeq_Survives_Its_Events_Expiring()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var feed = Feed(clock: () => now);
        feed.Publish(Alice, Payload("PlaybackStart", Alice));
        now = now.AddMinutes(20);
        var response = (await feed.ReadAsync(Alice, 1, 0, default))!;
        Assert.Equal(1, response.LatestSeq);
        Assert.Empty(response.Events!);
        Assert.False(response.Gap);
    }

    [Fact]
    public void Feed_Is_On_By_Default()
    {
        Assert.True(new PluginConfiguration().EnableUserEventFeed);
    }

    [Fact]
    public async Task Publishing_Is_Thread_Safe_And_Seq_Is_Unique()
    {
        var feed = Feed();
        var users = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToArray();
        await Task.WhenAll(users.Select(user => Task.Run(() =>
        {
            for (var i = 0; i < 100; i++) feed.Publish(user, Payload("PlaybackProgress", user));
        })));

        var seqs = new List<long>();
        foreach (var user in users)
        {
            var events = (await feed.ReadAsync(user, 0, 0, default))!.Events!;
            Assert.Equal(100, events.Count);
            Assert.Equal(events.Select(e => e.Seq).OrderBy(s => s), events.Select(e => e.Seq));
            seqs.AddRange(events.Select(e => e.Seq));
        }

        Assert.Equal(800, seqs.Distinct().Count());
        Assert.Equal(800, seqs.Max());
    }
}
