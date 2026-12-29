using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BmhTrakt;

internal sealed class RatingMatchPendingException() : Exception("等待选择对应条目");
internal sealed class RatingTargetException() : Exception("条目类型或编号不符，请选择对应条目。");
internal sealed class RatingToolException(string message, string state) : InvalidOperationException(message)
{
    public string State { get; } = state;
}
internal sealed record RatingCandidate(string Target, string Title, string Year, string Type)
{
    public string Label => string.Join(" · ", new[] { Title, Year, Type, Target }.Where(text => text.Length != 0));
    public Kind? ImdbKind => string.Concat(Type.Where(char.IsLetterOrDigit)).ToLowerInvariant() switch
    {
        "movie" or "short" or "shortfilm" or "tvmovie" => Kind.Movie,
        "tvepisode" or "episode" => Kind.Episode,
        "tvseries" or "tvminiseries" or "series" => Kind.Season,
        _ => null
    };
}
internal sealed record ImdbRating(RatingCandidate Title, int? Stars);
internal sealed record ImdbRead(string State, int? Stars = null);

internal sealed class McpRatings(RatingSite site, McpClient client)
{
    private static readonly string[] ImdbTools = ["auth_status", "search_titles", "get_my_rating", "set_my_rating"];
    private static readonly string[] DoubanTools = ["douban_query", "douban_records", "douban_record_get", "douban_record_edit"];

    public async Task<ServiceCheck> AccountAsync(CancellationToken stop, bool identityVerified = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
            if (!(site == RatingSite.Imdb ? ImdbTools : DoubanTools).All(name => tools.Any(tool => tool.Name == name)))
                throw new InvalidOperationException("MCP 服务的工具不完整，请检查安装版本。");
            // A restored preview already verified this login. Do not fetch a
            // collection page or a title rating just to check the same ID twice.
            if (identityVerified)
                return new("MCP 已连接", site == RatingSite.Imdb ? "IMDb 已登录" : "豆瓣已登录", DateTimeOffset.Now);
            if (site == RatingSite.Imdb)
            {
                var result = await CallAsync("auth_status", new(), timeout.Token);
                return new("MCP 已连接", Field(result, "authenticated").ValueKind switch
                {
                    JsonValueKind.True => "IMDb 已登录",
                    JsonValueKind.False => "请登录 IMDb",
                    _ => "IMDb 登录状态待验证"
                }, DateTimeOffset.Now);
            }
            var records = await CallAsync("douban_records", new()
            {
                ["kind"] = "movie", ["status"] = "collect", ["limit"] = 1
            }, timeout.Token);
            var metadata = Field(records, "metadata");
            var status = Text(metadata, "userId").Length != 0 && Field(metadata, "partial").ValueKind == JsonValueKind.False
                ? "豆瓣已登录" : "豆瓣登录状态待验证";
            return new("MCP 已连接", status, DateTimeOffset.Now);
        }
        catch (RatingToolException error) { return new("MCP 已连接", error.Message, DateTimeOffset.Now); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException("检查 MCP 账号超时。"); }
    }

    public async Task<IReadOnlyList<RatingCandidate>> SearchAsync(string query, CancellationToken stop)
    {
        var result = site == RatingSite.Imdb
            ? await CallAsync("search_titles", new() { ["query"] = query, ["limit"] = 10 }, stop)
            : await CallAsync("douban_query", new()
            {
                ["operation"] = "search", ["kind"] = "movie", ["query"] = query, ["limit"] = 10
            }, stop);
        if (result.ValueKind != JsonValueKind.Array)
            result = Field(result, site == RatingSite.Imdb ? "result" : "items");
        if (result.ValueKind != JsonValueKind.Array) throw InvalidReply();
        var candidates = new List<RatingCandidate>();
        foreach (var item in result.EnumerateArray())
        {
            var id = Text(item, "id");
            var target = Target(id);
            var title = Text(item, "title");
            if (target is not null && title.Length != 0)
                candidates.Add(new(target, title, Text(item, "year"), Text(item, "type")));
        }
        return candidates.DistinctBy(item => item.Target).ToArray();
    }

    public async Task<RatingCandidate> IdentifyAsync(string target, Kind kind, CancellationToken stop)
    {
        if (site == RatingSite.Imdb) return (await ReadImdbAsync(target, kind, stop)).Title;

        var id = Id(target);
        var detail = await CallAsync("douban_query", new()
        {
            ["operation"] = "info", ["kind"] = "movie", ["query"] = id
        }, stop);
        var isSeries = Number(detail, "episodes_count") > 0 || Text(detail, "episodes_info").Length != 0;
        var title = Text(detail, "title");
        if (Text(detail, "id") != id || title.Length == 0 ||
            (isSeries ? kind != Kind.Season : kind != Kind.Movie)) throw new RatingTargetException();
        return new(target, title, Text(detail, "year"), isSeries ? "剧集" : "电影");
    }

    public async Task<MatchChoice[]> MatchChoicesAsync(string query, Kind? kind, CancellationToken stop) =>
        (await SearchAsync(query, stop))
            .Where(item => site != RatingSite.Imdb || kind is null || item.ImdbKind is null || item.ImdbKind == kind)
            .Select(MatchChoice.From).ToArray();

    public async Task<ImdbRating> ReadImdbAsync(string target, Kind kind, CancellationToken stop)
    {
        var id = Id(target);
        var result = await CallAsync("get_my_rating", new() { ["title_id"] = id }, stop);
        var type = Text(result, "type");
        var title = Text(result, "title");
        var candidate = new RatingCandidate(target, title, Text(result, "year"), type);
        if (Text(result, "id") != id || kind == Kind.Season || candidate.ImdbKind != kind || title.Length == 0)
            throw new RatingTargetException();

        var rating = Field(result, "myRating");
        var stars = Number(result, "myRating");
        // IMDb Personal MCP omits myRating when the title has no personal vote.
        if (rating.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) && stars is not (>= 1 and <= 10))
            throw InvalidReply();
        return new(candidate, stars);
    }

    public async Task<int?> ReadPersonalAsync(string target, Kind kind, CancellationToken stop)
    {
        if (site == RatingSite.Imdb) return (await ReadImdbAsync(target, kind, stop)).Stars;
        var id = Id(target);
        var record = await ReadDoubanAsync(id, stop);
        var stars = Number(record, "rating");
        if (Text(record, "id") != id || Text(record, "kind") != "movie" ||
            Text(record, "status") is not ("none" or "wish" or "do" or "collect") ||
            Field(record, "rating").ValueKind != JsonValueKind.Null && stars is not (>= 1 and <= 5))
            throw InvalidReply();
        return stars;
    }

    private Task<JsonElement> ReadDoubanAsync(string id, CancellationToken stop) =>
        CallAsync("douban_record_get", new() { ["kind"] = "movie", ["id"] = id }, stop);

    public async Task<int> PublishAsync(string target, Kind kind, int stars, string comment, Action checkDraft,
        Action beforeImdbWrite, CancellationToken stop)
    {
        // Always recheck, including retries and titles just selected in the match dialog.
        var existing = await ReadPersonalAsync(target, kind, stop);
        checkDraft();
        if (existing is int recorded) return recorded;

        var id = Id(target);
        if (site == RatingSite.Imdb)
        {
            beforeImdbWrite();
            var result = await CallAsync("set_my_rating", new() { ["title_id"] = id, ["rating"] = stars }, stop);
            if (Text(result, "id") != id || Number(result, "rating") != stars ||
                (await ReadImdbAsync(target, kind, stop)).Stars != stars)
                throw new InvalidOperationException("尚未从 IMDb 回读到这次评分。");
            return stars;
        }

        bool Matches(JsonElement data) => Text(data, "id") == id && Text(data, "kind") == "movie" &&
            Text(data, "status") == "collect" && Number(data, "rating") == stars &&
            (comment.Length == 0 || NormalizeComment(Text(data, "comment")) == NormalizeComment(comment));

        var args = new Dictionary<string, object?>
        {
            ["kind"] = "movie", ["id"] = id, ["status"] = "collect", ["rating"] = stars, ["dryRun"] = false
        };
        if (comment.Length != 0) args["comment"] = comment;
        var written = await CallAsync("douban_record_edit", args, stop);
        if (Field(written, "verified").ValueKind != JsonValueKind.True ||
            Field(written, "dryRun").ValueKind != JsonValueKind.False || !Matches(Field(written, "after")) ||
            !Matches(await ReadDoubanAsync(id, stop)))
            throw new InvalidOperationException("尚未从豆瓣回读到这次评分或短评。");
        return stars;
    }

    private string Id(string target) => site.Subject(target) is string canonical
        ? new Uri(canonical).Segments[^1].Trim('/') : throw new RatingTargetException();

    private string? Target(string id) => site == RatingSite.Imdb ? RatingSites.ImdbTitle(id) :
        id.Length > 0 && id.All(char.IsAsciiDigit) ? $"https://movie.douban.com/subject/{id}/" : null;

    private static string NormalizeComment(string comment) => comment.ReplaceLineEndings("\n").Trim();

    private static JsonElement Field(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) ? value : default;

    private static string Text(JsonElement data, string key)
    {
        var value = Field(data, key);
        return value.ValueKind switch { JsonValueKind.String => value.GetString()!, JsonValueKind.Number => value.GetRawText(), _ => "" };
    }

    private static int? Number(JsonElement data, string key)
    {
        var value = Field(data, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    }

    private static InvalidOperationException InvalidReply() => new("MCP 返回的数据缺少条目或评分信息，请检查安装版本。");

    private async Task<JsonElement> CallAsync(string name, Dictionary<string, object?> args, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(125));
        CallToolResult result;
        try { result = await client.CallToolAsync(name, args, cancellationToken: timeout.Token); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException($"{site.Name()} MCP 请求超时。"); }
        catch (Exception) when (!stop.IsCancellationRequested)
        { throw new InvalidOperationException($"{site.Name()} MCP 连接中断，请稍后重试。"); }

        if (result.IsError == true)
        {
            var error = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
            bool Has(params string[] phrases) => phrases.Any(phrase => error.Contains(phrase, StringComparison.OrdinalIgnoreCase));
            if (Has("anti-bot", "challenge", "验证码", "访问验证", "风控"))
                throw new RatingToolException($"请完成 {site.Name()} 的访问验证后重试。", "challenge");
            if (site == RatingSite.Douban && Has("network request failed", "network_error", "fetch failed", "ECONNRESET"))
                throw new RatingToolException("豆瓣连接中断，请检查网络或代理后再试。", "wait");
            if (Has("auth_required", "requires sign", "session expired", "authenticated imdb cookies", "未登录", "登录已过期",
                "重新登录", "未找到本地登录态", "运行 login", "douban login", "imdb-auth", "invalid login", "授权已失效"))
                throw new RatingToolException($"请先在设置中登录 {site.Name()}。", "login");
            if (Has("rate_limit", "rate limited", "限流")) throw new RatingToolException($"{site.Name()} 限制访问频率，请稍后重试。", "wait");
            if (Has("条目不存在", "title not found")) throw new RatingTargetException();
            if (Has("原记录在编辑期间发生变化")) throw new RatingToolException("豆瓣记录已变更，请重新核对后再提交。", "wait");
            throw new RatingToolException($"{site.Name()} 未能完成请求，请检查连接和登录。", "wait");
        }
        if (result.StructuredContent is JsonElement data) return data;
        if (result.Content.Count == 1 && result.Content[0] is TextContentBlock text)
        {
            try { using var json = JsonDocument.Parse(text.Text); return json.RootElement.Clone(); }
            catch (JsonException) { }
        }
        throw InvalidReply();
    }
}
