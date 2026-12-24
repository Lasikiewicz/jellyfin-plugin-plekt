using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Plekt;

/// <summary>
/// Creates Jellyfin Webhook plugin-compatible payloads and posts them to Plekt.
/// </summary>
public sealed class PlektWebhookSender : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(30);
    internal static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = null };
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly IServerApplicationHost _applicationHost;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastProgressSent = new();
    private readonly LibraryContextResolver _libraryContextResolver;
    private readonly PlektEventFeed _eventFeed;
    private int _noEndpointWarned;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlektWebhookSender"/> class.
    /// </summary>
    /// <param name="httpClientFactory">Jellyfin's HTTP client factory.</param>
    /// <param name="libraryManager">Jellyfin's library manager for resolving library roots.</param>
    /// <param name="applicationHost">Jellyfin's server application host for reading the stable server ID.</param>
    /// <param name="eventFeed">The per-user event feed that users' own Plekt reads.</param>
    public PlektWebhookSender(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        IServerApplicationHost applicationHost,
        PlektEventFeed eventFeed)
    {
        _httpClientFactory = httpClientFactory;
        _eventFeed = eventFeed;
        _libraryManager = libraryManager;
        _applicationHost = applicationHost;
        _libraryContextResolver = new LibraryContextResolver(
            item => _libraryManager.GetCollectionFolders(item),
            () => _applicationHost.SystemId);
        _libraryManager.ItemUpdated += OnLibraryItemChanged;
        _libraryManager.ItemRemoved += OnLibraryItemChanged;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _libraryManager.ItemUpdated -= OnLibraryItemChanged;
        _libraryManager.ItemRemoved -= OnLibraryItemChanged;
    }

    private void OnLibraryItemChanged(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            _libraryContextResolver.Invalidate(e.Item);
        }
        catch (Exception)
        {
            // Never throw into Jellyfin's library manager callbacks.
        }
    }

    /// <summary>
    /// Posts a playback event for each user to Plekt.
    /// </summary>
    /// <param name="logger">Logger for delivery failures.</param>
    /// <param name="notificationType">The Jellyfin Webhook-style notification type.</param>
    /// <param name="item">The played item.</param>
    /// <param name="users">The users the event applies to.</param>
    /// <param name="positionTicks">The playback position in ticks.</param>
    /// <param name="playedToCompletion">Whether playback reached completion.</param>
    /// <param name="device">The device name.</param>
    /// <param name="deviceId">The device identifier.</param>
    /// <param name="client">The client application name.</param>
    /// <param name="sessionId">The play session identifier.</param>
    /// <returns>A task that completes when delivery has been attempted.</returns>
    public async Task SendPlaybackAsync(
        ILogger logger,
        string notificationType,
        BaseItem? item,
        IEnumerable<User> users,
        long? positionTicks,
        bool? playedToCompletion = null,
        string? device = null,
        string? deviceId = null,
        string? client = null,
        string? sessionId = null)
    {
        if (item is null || Plugin.Instance is null) return;
        foreach (var user in users)
        {
            // Progress events repeat every few seconds per session, so they are throttled.
            // Start and stop events are always sent, so Plekt sees every state change.
            var progressKey = $"{sessionId}|{item.Id}|{user.Id}";
            if (notificationType == "PlaybackProgress" && !ShouldSendProgress(progressKey)) continue;
            if (notificationType == "PlaybackStop") _lastProgressSent.TryRemove(progressKey, out _);

            var payload = CreatePayload(notificationType, item, user.Id, user.Username);
            AddPlaybackFields(payload, positionTicks, playedToCompletion, device, deviceId, client, sessionId);
            PublishToFeed(user.Id, payload, logger);
            await PostAsync(payload, logger).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Posts an explicit watched or unwatched change to Plekt.
    /// </summary>
    /// <param name="eventArgs">The user data save event.</param>
    /// <param name="logger">Logger for delivery failures.</param>
    /// <returns>A task that completes when delivery has been attempted.</returns>
    public async Task SendUserDataAsync(UserDataSaveEventArgs eventArgs, ILogger logger)
    {
        if (Plugin.Instance is null || eventArgs.Item is null) return;

        // Playback progress also saves user data. Only explicit toggles represent a
        // user changing the canonical watched flag.
        if (eventArgs.SaveReason != UserDataSaveReason.TogglePlayed) return;

        var payload = CreatePayload("UserDataSaved", eventArgs.Item, eventArgs.UserId, string.Empty);
        payload["SaveReason"] = eventArgs.SaveReason.ToString();
        payload["Played"] = eventArgs.UserData.Played;
        payload["PlaybackPositionTicks"] = eventArgs.UserData.PlaybackPositionTicks;
        if (eventArgs.UserData.LastPlayedDate.HasValue)
        {
            payload["LastPlayedDate"] = eventArgs.UserData.LastPlayedDate.Value;
        }

        PublishToFeed(eventArgs.UserId, payload, logger);

        if (await PostAsync(payload, logger).ConfigureAwait(false))
        {
            logger.LogInformation("Plekt watched-state change sent (played: {Played})", eventArgs.UserData.Played);
        }
    }

    // The feed gets every event the webhooks get, whether or not any webhook address is set.
    private void PublishToFeed(Guid userId, Dictionary<string, object?> payload, ILogger logger)
    {
        try
        {
            _eventFeed.Publish(userId, payload);
        }
        catch (Exception)
        {
            // The feed must never stop webhook delivery.
            logger.LogWarning("Plekt event feed could not store an event (unexpected error)");
        }
    }

    /// <summary>
    /// Serializes a payload exactly as it is posted to webhooks.
    /// </summary>
    /// <param name="payload">The payload.</param>
    /// <returns>The payload as a JSON element.</returns>
    internal static JsonElement SerializePayload(Dictionary<string, object?> payload) =>
        JsonSerializer.SerializeToElement(payload, JsonOptions);

    private bool ShouldSendProgress(string key)
    {
        var now = DateTimeOffset.UtcNow;
        if (_lastProgressSent.TryGetValue(key, out var last) && now - last < ProgressInterval) return false;

        _lastProgressSent[key] = now;
        if (_lastProgressSent.Count > 500)
        {
            // Forget sessions that have been quiet for an hour, so the map cannot grow without bound.
            foreach (var entry in _lastProgressSent)
            {
                if (now - entry.Value > TimeSpan.FromHours(1)) _lastProgressSent.TryRemove(entry.Key, out _);
            }
        }
        return true;
    }

    internal Dictionary<string, object?> CreatePayload(string notificationType, BaseItem item, Guid userId, string userName)
    {
        return CreatePayload(notificationType, item, userId, userName, _applicationHost.SystemId, _libraryContextResolver.Resolve(item));
    }

    internal static Dictionary<string, object?> CreatePayload(
        string notificationType,
        BaseItem item,
        Guid userId,
        string userName,
        string? serverId,
        Dictionary<string, object?> libraryContext)
    {
        var itemData = new Dictionary<string, object?>
        {
            ["Id"] = JellyfinId(item.Id),
            ["Type"] = item.GetType().Name,
            ["Name"] = item.Name,
            ["ProviderIds"] = item.ProviderIds,
            ["RunTimeTicks"] = item.RunTimeTicks,
            ["ProductionYear"] = item.ProductionYear,
            ["PremiereDate"] = item.PremiereDate,
            ["ParentId"] = JellyfinId(item.ParentId),
            ["ParentIndexNumber"] = item.ParentIndexNumber,
            ["IndexNumber"] = item.IndexNumber,
        };

        if (item is Episode episode)
        {
            itemData["SeriesId"] = JellyfinId(episode.SeriesId);
            itemData["SeriesName"] = episode.Series?.Name;
            itemData["SeriesProviderIds"] = episode.Series?.ProviderIds;
            itemData["SeriesProductionYear"] = episode.Series?.ProductionYear;
            if (episode.IndexNumberEnd.HasValue)
            {
                itemData["IndexNumberEnd"] = episode.IndexNumberEnd.Value;
            }
        }

        return new Dictionary<string, object?>
        {
            ["NotificationType"] = notificationType,
            ["ServerId"] = serverId,
            ["ItemId"] = JellyfinId(item.Id),
            ["ItemType"] = item.GetType().Name,
            ["Name"] = item.Name,
            ["Item"] = itemData,
            ["LibraryContext"] = libraryContext,
            ["PluginVersion"] = PluginVersion,
            ["UserId"] = JellyfinId(userId),
            ["UserName"] = userName,
            ["Timestamp"] = DateTimeOffset.UtcNow,
            ["UtcTimestamp"] = DateTimeOffset.UtcNow,
        };
    }

    // Jellyfin's API writes ids without dashes. Plekt keys echo markers and sessions by
    // that form, so a dashed id would never match them.
    private static string JellyfinId(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    private static void AddPlaybackFields(
        IDictionary<string, object?> payload,
        long? positionTicks,
        bool? playedToCompletion,
        string? device,
        string? deviceId,
        string? client,
        string? sessionId)
    {
        if (positionTicks.HasValue)
        {
            payload["PlaybackPositionTicks"] = positionTicks.Value;
            payload["PlaybackPosition"] = TimeSpan.FromTicks(positionTicks.Value).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
        }
        if (playedToCompletion.HasValue) payload["PlayedToCompletion"] = playedToCompletion.Value;
        if (!string.IsNullOrWhiteSpace(device)) payload["DeviceName"] = device;
        if (!string.IsNullOrWhiteSpace(deviceId)) payload["DeviceId"] = deviceId;
        if (!string.IsNullOrWhiteSpace(client)) payload["ClientName"] = client;
        if (!string.IsNullOrWhiteSpace(sessionId)) payload["SessionId"] = sessionId;
    }

    /// <summary>
    /// Gets this plugin's version, sent with every event so Plekt can tell when a newer plugin release exists.
    /// </summary>
    internal static string PluginVersion { get; } =
        typeof(PlektWebhookSender).Assembly.GetName().Version?.ToString() ?? string.Empty;

    internal static IReadOnlyList<Uri> ResolveEndpoints(PluginConfiguration? configuration, string? userId)
    {
        var urls = new List<string>();
        var primary = configuration?.WebhookUrl?.Trim();
        if (string.IsNullOrWhiteSpace(primary))
        {
            var baseUrl = configuration?.PlektUrl?.Trim().TrimEnd('/');
            var secret = configuration?.WebhookSecret?.Trim();
            if (!string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(secret))
                primary = $"{baseUrl}/api/webhook?token={Uri.EscapeDataString(secret)}";
        }
        if (!string.IsNullOrWhiteSpace(primary)) urls.Add(primary);

        if (Guid.TryParse(userId, out var incomingUser))
        {
            foreach (var entry in (configuration?.AdditionalWebhookUrls ?? string.Empty).Split(['\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = entry.Split('|', 2);
                if (parts.Length == 2 && Guid.TryParse(parts[0].Trim(), out var mappedUser) && incomingUser == mappedUser)
                    urls.Add(parts[1].Trim());
            }
        }
        return urls.Distinct(StringComparer.Ordinal)
            .Select(url => Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) ? uri : null)
            .Where(uri => uri is not null).Cast<Uri>().ToArray();
    }

    internal static void WarnNoEndpointOnce(ref int warned, ILogger logger)
    {
        if (Interlocked.Exchange(ref warned, 1) != 0) return;
        logger.LogWarning("Plekt webhook delivery skipped (no valid webhook address for this event). Shown once until Jellyfin restarts");
    }

    private async Task<bool> PostAsync(Dictionary<string, object?> payload, ILogger logger)
    {
        var endpoints = ResolveEndpoints(Plugin.Instance?.Configuration, payload.GetValueOrDefault("UserId")?.ToString());
        if (endpoints.Count == 0)
        {
            // The webhook address is optional (the user event feed works without one), so say it once per load.
            WarnNoEndpointOnce(ref _noEndpointWarned, logger);
            return false;
        }
        var succeeded = false;
        foreach (var endpoint in endpoints)
        {
            try
            {
                var client = _httpClientFactory.CreateClient(NamedClient.Default);
                using var timeout = new CancellationTokenSource(RequestTimeout);
                using var response = await client.PostAsJsonAsync(endpoint, payload, JsonOptions, timeout.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                succeeded = true;
            }
            catch (Exception ex)
            {
                // Do not log exception details: transport diagnostics can include request URLs.
                logger.LogWarning("Plekt webhook delivery failed ({Failure})", ex is HttpRequestException requestException
                    ? requestException.StatusCode?.ToString() ?? "network error"
                    : ex is TaskCanceledException ? "timeout" : "unexpected error");
            }
        }
        return succeeded;
    }
}
