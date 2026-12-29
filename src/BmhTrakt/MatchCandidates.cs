using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

// A search result can only fill a field. A series without an explicit season
// opens the season directory instead of supplying a whole-series mapping.
internal sealed record MatchChoice(string Target, string Title, string Detail, int? ShowId = null)
{
    public static MatchChoice From(RatingCandidate item) => new(item.Target, item.Title,
        string.Join(" · ", new[] { item.Year, item.Type, new Uri(item.Target).Segments[^1].Trim('/') }
            .Where(s => s.Length > 0)));
}

internal sealed record TraktSearch(Kind? Kind, int? Year, int? Season, int? Episode)
{
    // Recent playback saves the season. The source card already identifies the episode.
    public static TraktSearch For(RecentItem item) => new(item.IsEpisode ? BmhTrakt.Kind.Season : BmhTrakt.Kind.Movie,
        item.Year, item.Season, item.Episode);

    public MatchChoice Show(int id, string title, int? year, int? number)
    {
        var url = $"https://trakt.tv/shows/{id}";
        var description = number.HasValue ? $"第 {number} 季" : "剧集 · 选择季度 ›";
        if (number.HasValue)
        {
            url += $"/seasons/{number}";
            if (Kind == BmhTrakt.Kind.Episode && Episode.HasValue) url += $"/episodes/{Episode}";
            if (Episode.HasValue) description += $"第 {Episode} 集";
        }
        return new(url, title, Details(year, description, id), number.HasValue ? null : id);
    }

    public static MatchChoice Movie(int id, string title, int? year) =>
        new($"https://trakt.tv/movies/{id}", title, Details(year, "电影", id));

    private static string Details(int? year, string type, int id) =>
        (year.HasValue ? $"{year} · " : "") + $"{type} · Trakt {id}";
}

internal sealed partial class TraktClient
{
    private Task<JsonElement> SearchTitlesAsync(string types, string query, int? year, CancellationToken stop)
    {
        var search = $"search/{types}?query={Escape(query)}&limit=12";
        if (year.HasValue) search += $"&years={year}";
        return RequestAsync(search, HttpMethod.Get, null, null, stop);
    }

    // Manual suggestions bypass negative caching and can include alternative
    // titles and release years. They never change the automatic resolver.
    public async Task<MatchChoice[]> MatchTitlesAsync(TraktSearch source, string query, CancellationToken stop)
    {
        var types = source.Kind switch { Kind.Movie => "movie", null => "movie,show", _ => "show" };
        var result = await SearchTitlesAsync(types, query.Trim(), null, stop);
        var key = RecentItem.Normalize(query);
        var choices = new List<(MatchChoice Choice, int Order)>();
        foreach (var entry in result.Items())
        {
            var type = entry.Text("type") ?? types;
            if (type is not ("movie" or "show") || types != "movie,show" && type != types) continue;
            var item = entry.Prop(type);
            var year = item.Number("year");
            if (item.Prop("ids").Number("trakt") is not int id || id <= 0 ||
                item.Text("title") is not string title || string.IsNullOrWhiteSpace(title)) continue;
            var choice = type == "movie" ? TraktSearch.Movie(id, title, year) : source.Show(id, title, year, source.Season);
            var score = (RecentItem.Normalize(title) == key ? 2 : 0) + (source.Year is int y && year == y ? 1 : 0);
            choices.Add((choice, score));
        }
        return choices.OrderByDescending(c => c.Order).Select(c => c.Choice).DistinctBy(c => c.Target).ToArray();
    }

    public async Task<MatchChoice[]> MatchSeasonsAsync(TraktSearch source, int show, string title, CancellationToken stop)
    {
        var result = await RequestAsync($"shows/{show}/seasons?extended=full", HttpMethod.Get, null, null, stop);
        var choices = new List<MatchChoice>();
        foreach (var item in result.Items())
        {
            if (item.Number("number") is not int number || number <= 0 ||
                source.Season.HasValue && source.Season != number ||
                item.Number("episode_count") is > 0 and var count && count < source.Episode) continue;
            var year = DateTimeOffset.TryParse(item.Text("first_aired"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var aired) ? aired.UtcDateTime.Year : (int?)null;
            choices.Add(source.Show(show, title, year, number));
        }
        return choices.DistinctBy(c => c.Target).ToArray();
    }

    public async Task<MatchChoice[]> RecentChoicesAsync(RecentItem item, string query, CancellationToken stop)
    {
        var source = TraktSearch.For(item);
        if (item is { IsEpisode: true, Season: null } && query == item.Title &&
            store.Get("mapping:" + item.TitleKey) is null && store.GetJson<Media>("title:" + item.TitleKey) is { Id: > 0 } known)
        {
            var seasons = await MatchSeasonsAsync(source, known.Id, known.Title, stop);
            if (seasons.Length != 0) return seasons;
        }
        return await MatchTitlesAsync(source, query, stop);
    }
}
