using System.Collections.Concurrent;
using System.Globalization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Plekt;

/// <summary>
/// Resolves a Jellyfin item's actual library root(s) into a versioned
/// <c>LibraryContext</c> dictionary with short-lived caching and library-change invalidation.
/// </summary>
internal sealed class LibraryContextResolver
{
    private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(60);
    private readonly Func<BaseItem, IEnumerable<Folder>?> _getCollectionFolders;
    private readonly Func<string?> _getServerId;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _cacheTtl;
    private readonly ConcurrentDictionary<string, (Dictionary<string, object?> Context, DateTimeOffset ExpiresAt)> _cache = new();

    public LibraryContextResolver(
        Func<BaseItem, IEnumerable<Folder>?> getCollectionFolders,
        Func<string?> getServerId,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? cacheTtl = null)
    {
        _getCollectionFolders = getCollectionFolders;
        _getServerId = getServerId;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
    }

    public Dictionary<string, object?> Resolve(BaseItem item)
    {
        var serverId = _getServerId();
        var itemId = JellyfinId(item.Id);
        var seriesId = item is Episode episode ? JellyfinId(episode.SeriesId) : string.Empty;
        var cacheKey = $"{itemId}|{JellyfinId(item.ParentId)}|{seriesId}";
        var now = _utcNow();
        if (_cache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > now)
        {
            return cached.Context;
        }

        Dictionary<string, object?> resolved;
        var shouldCache = true;
        try
        {
            var folders = _getCollectionFolders(item) ?? Array.Empty<Folder>();
            var distinct = folders
                .Where(f => f is not null && f.Id != Guid.Empty)
                .GroupBy(f => JellyfinId(f.Id))
                .Select(g => g.First())
                .ToList();

            if (distinct.Count == 1)
            {
                var root = distinct[0];
                var rootId = JellyfinId(root.Id);
                resolved = new Dictionary<string, object?>
                {
                    ["Version"] = 1,
                    ["ServerId"] = serverId,
                    ["ItemId"] = itemId,
                    ["LibraryId"] = rootId,
                    ["LibraryIds"] = new[] { rootId },
                    ["LibraryName"] = root.Name,
                    ["CollectionType"] = (root as ICollectionFolder)?.CollectionType?.ToString(),
                    ["ResolutionStatus"] = "resolved",
                };
            }
            else if (distinct.Count > 1)
            {
                resolved = new Dictionary<string, object?>
                {
                    ["Version"] = 1,
                    ["ServerId"] = serverId,
                    ["ItemId"] = itemId,
                    ["LibraryId"] = null,
                    ["LibraryIds"] = distinct.Select(f => JellyfinId(f.Id)).ToArray(),
                    ["LibraryName"] = null,
                    ["CollectionType"] = null,
                    ["ResolutionStatus"] = "ambiguous",
                };
            }
            else
            {
                resolved = new Dictionary<string, object?>
                {
                    ["Version"] = 1,
                    ["ServerId"] = serverId,
                    ["ItemId"] = itemId,
                    ["LibraryId"] = null,
                    ["LibraryIds"] = Array.Empty<string>(),
                    ["LibraryName"] = null,
                    ["CollectionType"] = null,
                    ["ResolutionStatus"] = "unresolved",
                };
            }
        }
        catch (Exception)
        {
            // Never throw into Jellyfin's playback/save callbacks, and never cache transient errors.
            shouldCache = false;
            resolved = new Dictionary<string, object?>
            {
                ["Version"] = 1,
                ["ServerId"] = serverId,
                ["ItemId"] = itemId,
                ["LibraryId"] = null,
                ["LibraryIds"] = Array.Empty<string>(),
                ["LibraryName"] = null,
                ["CollectionType"] = null,
                ["ResolutionStatus"] = "unresolved",
            };
        }

        if (shouldCache)
        {
            if (_cache.Count > 500)
            {
                foreach (var entry in _cache)
                {
                    if (entry.Value.ExpiresAt <= now) _cache.TryRemove(entry.Key, out _);
                }
            }
            _cache[cacheKey] = (resolved, now.Add(_cacheTtl));
        }
        return resolved;
    }

    public void Invalidate(BaseItem? item = null)
    {
        if (item is null || item is Folder || item is Series || item is Season)
        {
            _cache.Clear();
            return;
        }
        var prefix = JellyfinId(item.Id) + "|";
        foreach (var key in _cache.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _cache.TryRemove(key, out _);
            }
        }
    }

    private static string JellyfinId(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);
}
