using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Plekt;

/// <summary>
/// Plekt connection settings.
/// </summary>
public sealed class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the complete webhook address copied from Plekt.
    /// </summary>
    public string WebhookUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets additional user ID and webhook address pairs.</summary>
    public string AdditionalWebhookUrls { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether each signed-in user's own Plekt may read
    /// that user's playback events from <c>GET /Plekt/Events</c>. On by default.
    /// </summary>
    public bool EnableUserEventFeed { get; set; } = true;

    /// <summary>
    /// Gets or sets the legacy base URL used by earlier plugin versions.
    /// </summary>
    public string PlektUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the legacy webhook secret used by earlier plugin versions.
    /// </summary>
    public string WebhookSecret { get; set; } = string.Empty;
}
