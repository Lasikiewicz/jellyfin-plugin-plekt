using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Controller;

namespace Jellyfin.Plugin.Plekt;

/// <summary>
/// Keeps a short, bounded, in-memory list of each user's recent Plekt events so that user's
/// own Plekt can read them through <c>GET /Plekt/Events</c>. Nothing is persisted.
/// </summary>
public sealed class PlektEventFeed
{
    /// <summary>The most events kept per user.</summary>
    internal const int MaxEventsPerUser = 200;

    /// <summary>The longest a long poll may wait, in seconds.</summary>
    internal const int MaxWaitSeconds = 25;

    /// <summary>The most requests allowed to wait at once, across all users.</summary>
    internal const int MaxWaitersTotal = 100;

    /// <summary>The most requests allowed to wait at once for one user.</summary>
    internal const int MaxWaitersPerUser = 4;

    /// <summary>The longest an event is kept.</summary>
    internal static readonly TimeSpan MaxEventAge = TimeSpan.FromMinutes(15);

    private static readonly JsonSerializerOptions ResponseJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _lock = new();
    private readonly Dictionary<Guid, UserBuffer> _buffers = new();
    private readonly Func<bool> _isEnabled;
    private readonly Func<string?> _getServerId;
    private readonly Func<DateTimeOffset> _utcNow;
    private long _latestSeq;
    private int _waitersTotal;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlektEventFeed"/> class.
    /// </summary>
    /// <param name="applicationHost">Jellyfin's server application host for reading the stable server ID.</param>
    public PlektEventFeed(IServerApplicationHost applicationHost)
        : this(() => Plugin.Instance?.Configuration.EnableUserEventFeed ?? false, () => applicationHost.SystemId)
    {
    }

    internal PlektEventFeed(Func<bool> isEnabled, Func<string?> getServerId, Func<DateTimeOffset>? utcNow = null)
    {
        _isEnabled = isEnabled;
        _getServerId = getServerId;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        BootId = Guid.NewGuid().ToString("N", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Gets the random identifier generated when the plugin loaded.</summary>
    public string BootId { get; }

    /// <summary>Gets a value indicating whether the owner allows the feed.</summary>
    internal bool IsEnabled => _isEnabled();

    /// <summary>
    /// Adds an event for one user. The payload is serialized now, exactly as the webhook sender serializes it.
    /// </summary>
    /// <param name="userId">The Jellyfin user the event belongs to.</param>
    /// <param name="payload">The webhook payload built for that user.</param>
    public void Publish(Guid userId, Dictionary<string, object?> payload)
    {
        if (userId == Guid.Empty) return;
        if (!IsEnabled)
        {
            Clear();
            return;
        }

        var json = PlektWebhookSender.SerializePayload(payload);
        TaskCompletionSource signal;
        lock (_lock)
        {
            var now = _utcNow();
            var seq = ++_latestSeq;
            if (!_buffers.TryGetValue(userId, out var buffer))
            {
                buffer = new UserBuffer();
                _buffers[userId] = buffer;
            }

            buffer.Entries.Enqueue(new Entry(seq, now, json));
            buffer.LatestSeq = seq;
            while (buffer.Entries.Count > MaxEventsPerUser) buffer.Drop();
            foreach (var other in _buffers.Values) other.PruneOlderThan(now - MaxEventAge);

            signal = buffer.Signal;
            buffer.Signal = NewSignal();
        }

        signal.TrySetResult();
    }

    /// <summary>
    /// Reads one user's events newer than <paramref name="after"/>, waiting up to
    /// <paramref name="waitSeconds"/> seconds for one to arrive when there are none yet.
    /// </summary>
    /// <param name="userId">The authenticated Jellyfin user.</param>
    /// <param name="after">The last sequence number the caller already has.</param>
    /// <param name="waitSeconds">How long to wait for a new event (0 to 25).</param>
    /// <param name="cancellationToken">The request's cancellation token.</param>
    /// <returns>The feed response, or <c>null</c> when too many requests are already waiting.</returns>
    public async Task<FeedResponse?> ReadAsync(Guid userId, long after, int waitSeconds, CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            Clear();
            return new FeedResponse { Enabled = false, PluginVersion = PlektWebhookSender.PluginVersion, ServerId = _getServerId() };
        }

        var wait = TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0, MaxWaitSeconds));
        // Measured on the system clock, not the event clock, so waits always end on time.
        var deadline = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        var waiting = false;
        UserBuffer? waitingBuffer = null;
        try
        {
            while (true)
            {
                Task signal;
                lock (_lock)
                {
                    var response = Snapshot(userId, after);
                    var remaining = TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64));
                    if (response.Events!.Count > 0 || remaining <= TimeSpan.Zero) return response;

                    if (!_buffers.TryGetValue(userId, out var buffer))
                    {
                        buffer = new UserBuffer();
                        _buffers[userId] = buffer;
                    }

                    if (!waiting)
                    {
                        if (_waitersTotal >= MaxWaitersTotal || buffer.Waiters >= MaxWaitersPerUser) return null;
                        _waitersTotal++;
                        buffer.Waiters++;
                        waiting = true;
                        waitingBuffer = buffer;
                    }

                    signal = buffer.Signal.Task.WaitAsync(remaining, cancellationToken);
                }

                try
                {
                    await signal.ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Fall through: the next pass returns an empty list once the deadline has passed.
                }
            }
        }
        finally
        {
            if (waiting)
            {
                lock (_lock)
                {
                    _waitersTotal--;
                    waitingBuffer!.Waiters--;
                }
            }
        }
    }

    /// <summary>Serializes a feed response with the field names Plekt reads.</summary>
    /// <param name="response">The response to serialize.</param>
    /// <returns>The JSON text.</returns>
    internal static string Serialize(FeedResponse response) => JsonSerializer.Serialize(response, ResponseJsonOptions);

    private FeedResponse Snapshot(Guid userId, long after)
    {
        var now = _utcNow();
        var events = new List<FeedEvent>();
        _buffers.TryGetValue(userId, out var buffer);
        buffer?.PruneOlderThan(now - MaxEventAge);

        // Only the caller's own numbers are reported, so the response reveals nothing about other users.
        var latestSeq = buffer?.LatestSeq ?? 0;

        // A cursor ahead of the caller's latest number came from an earlier boot: return everything buffered.
        var fromEarlierBoot = after > latestSeq;
        var from = fromEarlierBoot || after < 0 ? 0 : after;
        var gap = fromEarlierBoot || from < (buffer?.LastDroppedSeq ?? 0);
        if (buffer is not null)
        {
            foreach (var entry in buffer.Entries)
            {
                if (entry.Seq > from) events.Add(new FeedEvent { Seq = entry.Seq, Payload = entry.Payload });
            }
        }

        return new FeedResponse
        {
            Enabled = true,
            PluginVersion = PlektWebhookSender.PluginVersion,
            ServerId = _getServerId(),
            BootId = BootId,
            LatestSeq = latestSeq,
            Gap = gap,
            Events = events,
        };
    }

    private void Clear()
    {
        lock (_lock)
        {
            foreach (var buffer in _buffers.Values)
            {
                while (buffer.Entries.Count > 0) buffer.Drop();
            }
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record Entry(long Seq, DateTimeOffset AddedAt, JsonElement Payload);

    private sealed class UserBuffer
    {
        public Queue<Entry> Entries { get; } = new();

        public TaskCompletionSource Signal { get; set; } = NewSignal();

        public long LastDroppedSeq { get; private set; }

        public long LatestSeq { get; set; }

        public int Waiters { get; set; }

        public void Drop() => LastDroppedSeq = Entries.Dequeue().Seq;

        public void PruneOlderThan(DateTimeOffset cutoff)
        {
            while (Entries.Count > 0 && Entries.Peek().AddedAt < cutoff) Drop();
        }
    }

    /// <summary>The <c>GET /Plekt/Events</c> response.</summary>
    public sealed class FeedResponse
    {
        /// <summary>Gets a value indicating whether the owner allows the feed.</summary>
        [JsonPropertyName("enabled")]
        public bool Enabled { get; init; }

        /// <summary>Gets the plugin version.</summary>
        [JsonPropertyName("pluginVersion")]
        public string PluginVersion { get; init; } = string.Empty;

        /// <summary>Gets the Jellyfin server ID.</summary>
        [JsonPropertyName("serverId")]
        public string? ServerId { get; init; }

        /// <summary>Gets the random identifier generated when the plugin loaded.</summary>
        [JsonPropertyName("bootId")]
        public string? BootId { get; init; }

        /// <summary>Gets the caller's own newest sequence number since the plugin loaded (0 if none).</summary>
        [JsonPropertyName("latestSeq")]
        public long? LatestSeq { get; init; }

        /// <summary>Gets a value indicating whether events after the caller's cursor may have been dropped.</summary>
        [JsonPropertyName("gap")]
        public bool? Gap { get; init; }

        /// <summary>Gets the caller's events, oldest first.</summary>
        [JsonPropertyName("events")]
        public IReadOnlyList<FeedEvent>? Events { get; init; }
    }

    /// <summary>One buffered event.</summary>
    public sealed class FeedEvent
    {
        /// <summary>Gets the event's sequence number.</summary>
        [JsonPropertyName("seq")]
        public long Seq { get; init; }

        /// <summary>Gets the exact webhook payload for this event.</summary>
        [JsonPropertyName("payload")]
        [JsonConverter(typeof(RawJsonConverter))]
        public JsonElement Payload { get; init; }
    }

    // Writes the stored payload text unchanged, so it matches the webhook body byte for byte.
    private sealed class RawJsonConverter : JsonConverter<JsonElement>
    {
        public override JsonElement Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            JsonElement.ParseValue(ref reader);

        public override void Write(Utf8JsonWriter writer, JsonElement value, JsonSerializerOptions options) =>
            writer.WriteRawValue(value.GetRawText(), skipInputValidation: true);
    }
}
