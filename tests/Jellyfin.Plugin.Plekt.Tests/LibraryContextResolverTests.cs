using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyfin.Plugin.Plekt.Tests;

public class LibraryContextResolverTests
{
    private static readonly Guid MoviesLibId = Guid.Parse("f137a2dd-21bb-c1b9-9aa5-c0f6bf02a805");
    private static readonly Guid ShowsLibId = Guid.Parse("a656b907-eb3a-7353-2e40-e44b968d0225");
    private static readonly Guid HomeVideosLibId = Guid.Parse("1f784766-0f37-4e4a-ef83-7afc6e604170");
    private const string ServerId = "69400944d86743929fc9b50650292969";

    private static CollectionFolder Library(Guid id, string name, CollectionType? collectionType) => new()
    {
        Id = id,
        Name = name,
        CollectionType = collectionType,
    };

    private static Movie SampleMovie() => new()
    {
        Id = Guid.Parse("121fa740-7ba8-baac-de82-f1859349fd4d"),
        ParentId = Guid.Parse("7adb9568-5a6f-4798-a707-dcd8e2e22b9d"),
        Name = "10 Things I Hate About You",
        ProductionYear = 1999,
        ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "4951", ["Imdb"] = "tt0147800" },
    };

    private static Episode SampleEpisode() => new()
    {
        Id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
        ParentId = Guid.Parse("04a667ff-f359-d07a-11b3-80be2ee81c20"),
        SeriesId = Guid.Parse("edbf07aa-7ea9-4b91-dba5-9218443cb9e5"),
        Name = "Pilot",
        ParentIndexNumber = 1,
        IndexNumber = 1,
        ProviderIds = new Dictionary<string, string> { ["Tvdb"] = "11767183" },
    };

    [Fact]
    public void Resolve_Movie_Episode_Series_Season_Uses_32Hex_Guid_Matching_Jellyfin_Api()
    {
        var moviesLib = Library(MoviesLibId, "Movies", CollectionType.movies);
        var showsLib = Library(ShowsLibId, "Shows", CollectionType.tvshows);
        var resolver = new LibraryContextResolver(
            item => item is Movie ? new Folder[] { moviesLib } : new Folder[] { showsLib },
            () => ServerId);

        var movieCtx = resolver.Resolve(SampleMovie());
        Assert.Equal(1, movieCtx["Version"]);
        Assert.Equal(ServerId, movieCtx["ServerId"]);
        Assert.Equal("121fa7407ba8baacde82f1859349fd4d", movieCtx["ItemId"]);
        Assert.Equal("f137a2dd21bbc1b99aa5c0f6bf02a805", movieCtx["LibraryId"]);
        Assert.Equal(new[] { "f137a2dd21bbc1b99aa5c0f6bf02a805" }, (string[])movieCtx["LibraryIds"]!);
        Assert.Equal("Movies", movieCtx["LibraryName"]);
        Assert.Equal("movies", movieCtx["CollectionType"]);
        Assert.Equal("resolved", movieCtx["ResolutionStatus"]);

        // Episode ParentId is the Season, NOT the library root — resolver must report library root.
        var episode = SampleEpisode();
        var epCtx = resolver.Resolve(episode);
        Assert.Equal("a656b907eb3a73532e40e44b968d0225", epCtx["LibraryId"]);
        Assert.NotEqual(episode.ParentId.ToString("N"), epCtx["LibraryId"]);
        Assert.Equal("resolved", epCtx["ResolutionStatus"]);

        var series = new Series { Id = Guid.Parse("edbf07aa-7ea9-4b91-dba5-9218443cb9e5"), Name = "The Beauty" };
        var seriesCtx = resolver.Resolve(series);
        Assert.Equal("a656b907eb3a73532e40e44b968d0225", seriesCtx["LibraryId"]);
        Assert.Equal("resolved", seriesCtx["ResolutionStatus"]);

        var season = new Season { Id = Guid.Parse("04a667ff-f359-d07a-11b3-80be2ee81c20"), Name = "Season 1", SeriesId = series.Id };
        var seasonCtx = resolver.Resolve(season);
        Assert.Equal("a656b907eb3a73532e40e44b968d0225", seasonCtx["LibraryId"]);
        Assert.Equal("resolved", seasonCtx["ResolutionStatus"]);
    }

    [Fact]
    public void Resolve_Ambiguous_And_Unresolved_Are_Explicit_Without_Guessing()
    {
        var moviesLib = Library(MoviesLibId, "Movies", CollectionType.movies);
        var homeLib = Library(HomeVideosLibId, "Home Videos", CollectionType.homevideos);

        var ambiguousResolver = new LibraryContextResolver(
            _ => new Folder[] { moviesLib, homeLib },
            () => ServerId);
        var ambiguous = ambiguousResolver.Resolve(SampleMovie());
        Assert.Equal("ambiguous", ambiguous["ResolutionStatus"]);
        Assert.Null(ambiguous["LibraryId"]);
        Assert.Equal(
            new[] { "f137a2dd21bbc1b99aa5c0f6bf02a805", "1f7847660f374e4aef837afc6e604170" },
            (string[])ambiguous["LibraryIds"]!);

        var emptyResolver = new LibraryContextResolver(
            _ => Array.Empty<Folder>(),
            () => ServerId);
        var unresolved = emptyResolver.Resolve(SampleMovie());
        Assert.Equal("unresolved", unresolved["ResolutionStatus"]);
        Assert.Null(unresolved["LibraryId"]);
        Assert.Empty((string[])unresolved["LibraryIds"]!);
    }

    [Fact]
    public void Resolve_Exception_Returns_Unresolved_Without_Throwing_Or_Caching()
    {
        var calls = 0;
        var moviesLib = Library(MoviesLibId, "Movies", CollectionType.movies);
        var resolver = new LibraryContextResolver(
            _ =>
            {
                calls++;
                if (calls == 1) throw new InvalidOperationException("transient");
                return new Folder[] { moviesLib };
            },
            () => ServerId);

        var first = resolver.Resolve(SampleMovie());
        Assert.Equal("unresolved", first["ResolutionStatus"]);

        var second = resolver.Resolve(SampleMovie());
        Assert.Equal("resolved", second["ResolutionStatus"]);
        Assert.Equal("f137a2dd21bbc1b99aa5c0f6bf02a805", second["LibraryId"]);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Resolve_Caches_Within_Ttl_And_Refreshes_On_Move_Or_Invalidation()
    {
        var now = new DateTimeOffset(2026, 11, 22, 3, 0, 0, TimeSpan.Zero);
        var current = Library(MoviesLibId, "Movies", CollectionType.movies);
        var calls = 0;
        var resolver = new LibraryContextResolver(
            _ =>
            {
                calls++;
                return new Folder[] { current };
            },
            () => ServerId,
            () => now,
            TimeSpan.FromSeconds(60));

        var movie = SampleMovie();
        Assert.Equal("f137a2dd21bbc1b99aa5c0f6bf02a805", resolver.Resolve(movie)["LibraryId"]);
        Assert.Equal("f137a2dd21bbc1b99aa5c0f6bf02a805", resolver.Resolve(movie)["LibraryId"]);
        Assert.Equal(1, calls);

        // Item moved to a new parent folder -> immediate cache miss.
        current = Library(HomeVideosLibId, "Home Videos", CollectionType.homevideos);
        movie.ParentId = Guid.NewGuid();
        Assert.Equal("1f7847660f374e4aef837afc6e604170", resolver.Resolve(movie)["LibraryId"]);
        Assert.Equal(2, calls);

        // Library folder updated -> invalidate clears cache immediately.
        current = Library(ShowsLibId, "Shows", CollectionType.tvshows);
        resolver.Invalidate(current);
        Assert.Equal("a656b907eb3a73532e40e44b968d0225", resolver.Resolve(movie)["LibraryId"]);
        Assert.Equal(3, calls);

        // TTL expiry refreshes.
        current = Library(MoviesLibId, "Movies", CollectionType.movies);
        now = now.AddSeconds(61);
        Assert.Equal("f137a2dd21bbc1b99aa5c0f6bf02a805", resolver.Resolve(movie)["LibraryId"]);
        Assert.Equal(4, calls);
    }

    [Fact]
    public void CreatePayload_Emits_Versioned_LibraryContext_And_ServerId_And_Serializes_Cleanly()
    {
        var resolver = new LibraryContextResolver(
            _ => new Folder[] { Library(MoviesLibId, "Movies", CollectionType.movies) },
            () => ServerId);
        var movie = SampleMovie();
        var ctx = resolver.Resolve(movie);
        var userId = Guid.Parse("6c79f630-b7a8-4edf-a21c-eafad0a5bb27");

        var payload = PlektWebhookSender.CreatePayload("PlaybackStop", movie, userId, "admin", ServerId, ctx);
        var json = JsonNode.Parse(JsonSerializer.Serialize(payload))!;

        Assert.Equal("PlaybackStop", (string?)json["NotificationType"]);
        Assert.Equal(ServerId, (string?)json["ServerId"]);
        Assert.Equal("121fa7407ba8baacde82f1859349fd4d", (string?)json["ItemId"]);
        Assert.Equal("6c79f630b7a84edfa21ceafad0a5bb27", (string?)json["UserId"]);
        var lc = json["LibraryContext"]!;
        Assert.Equal(1, (int?)lc["Version"]);
        Assert.Equal(ServerId, (string?)lc["ServerId"]);
        Assert.Equal("121fa7407ba8baacde82f1859349fd4d", (string?)lc["ItemId"]);
        Assert.Equal("f137a2dd21bbc1b99aa5c0f6bf02a805", (string?)lc["LibraryId"]);
        Assert.Equal("Movies", (string?)lc["LibraryName"]);
        Assert.Equal("movies", (string?)lc["CollectionType"]);
        Assert.Equal("resolved", (string?)lc["ResolutionStatus"]);
    }
}
