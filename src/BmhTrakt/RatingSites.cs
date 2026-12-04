using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace BmhTrakt;

internal enum RatingSite { Trakt, Imdb, Douban }

internal sealed record ImdbCheck(string Target, string? Viewer, DateTimeOffset Due, Guid Attempt,
    bool Legacy = false, int Tries = 0, string Status = "waiting", int? WebsiteStars = null)
{
    public bool CanSubmit => Status is "different" or "unrated" or "rejected";
    public string Label => Status switch
    {
        "different" => $"IMDb 当前为 {WebsiteStars} 分",
        "unrated" => "IMDb 显示尚未评分",
        "rejected" => "IMDb 未接受提交，可重试",
        "login" => "请登录 IMDb 后核对",
        "challenge" => "请完成 IMDb 的访问验证",
        "viewer" => "请切回提交时的 IMDb 账号",
        _ => Legacy ? "等待核对已有评分" : "已发送，待 IMDb 确认"
    };
}

internal static class RatingSites
{
    public static IReadOnlyList<RatingSite> For(Kind kind) => kind switch
    {
        Kind.Movie => [RatingSite.Imdb, RatingSite.Douban],
        Kind.Episode => [RatingSite.Trakt, RatingSite.Imdb],
        Kind.Season => [RatingSite.Trakt, RatingSite.Douban],
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static string Name(this RatingSite site) => site switch
    {
        RatingSite.Imdb => "IMDb", RatingSite.Douban => "豆瓣", _ => "Trakt"
    };

    public static int Stars(this RatingSite site, int score) =>
        site == RatingSite.Douban ? SyncRules.DoubanStars(score) : score;

    public static bool Published(this Draft draft, RatingSite site) => site switch
    {
        RatingSite.Trakt => draft.TraktDone, RatingSite.Imdb => draft.ImdbDone, _ => draft.DoubanDone
    };

    public static bool FullyPublished(this Draft draft) => For(draft.Media.Kind).All(draft.Published);

    public static Draft Edit(this Draft draft, int? score, string comment)
    {
        if (score is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(score));
        comment = draft.Media.Kind == Kind.Episode ? "" : comment.Trim();
        bool sameStars = draft.Stars == score;
        bool sameDoubanStars = score.HasValue && draft.Stars is >= 1 and <= 10 &&
            SyncRules.DoubanStars(draft.Stars.Value) == SyncRules.DoubanStars(score.Value);
        return draft with { Stars = score, Comment = comment, State = "pending",
            TraktDone = draft.TraktDone && sameStars, ImdbDone = draft.ImdbDone && sameStars,
            ImdbCheck = sameStars ? draft.ImdbCheck : null,
            DoubanDone = draft.DoubanDone && sameDoubanStars && draft.Comment.Trim() == comment };
    }

    public static string? ImdbTitle(string? id) => id is not null && Regex.IsMatch(id, @"^tt[0-9]{5,12}\z")
        ? "https://www.imdb.com/title/" + id + "/" : null;

    public static string? Subject(this RatingSite site, string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
        if (site == RatingSite.Imdb && uri.IdnHost is "imdb.com" or "www.imdb.com")
        {
            var match = Regex.Match(uri.AbsolutePath, @"^/(?:[a-z]{2}(?:-[a-zA-Z]{2})?/)?title/(tt[0-9]{5,12})/?$");
            if (match.Success) return ImdbTitle(match.Groups[1].Value);
        }
        if (site == RatingSite.Douban && uri.IdnHost == "movie.douban.com" &&
            Regex.IsMatch(uri.AbsolutePath, @"^/subject/[0-9]+/?$"))
            return "https://movie.douban.com" + uri.AbsolutePath.TrimEnd('/') + "/";
        return null;
    }

    public static string Search(this RatingSite site, Media media, string? exactImdb = null)
    {
        var term = exactImdb ?? (media.Kind switch
        {
            Kind.Season => $"{media.Title} 第{media.Season}季",
            Kind.Episode => $"{media.Title} S{media.Season:00}E{media.Episode:00}",
            _ => $"{media.Title} {media.Year}".Trim()
        });
        var prefix = site == RatingSite.Douban ? "https://search.douban.com/movie/subject_search?search_text="
            : "https://www.imdb.com/find/?q=";
        return prefix + Uri.EscapeDataString(term);
    }

    public static string Login(this RatingSite site) => site == RatingSite.Imdb
        ? "https://www.imdb.com/registration/signin/" : "https://accounts.douban.com/passport/login?source=movie";
    public static string Account(this RatingSite site) => site == RatingSite.Imdb
        ? "https://www.imdb.com/registration/accountsettings/" : "https://www.douban.com/mine/";
}
