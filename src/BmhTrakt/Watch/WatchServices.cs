using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal sealed record WatchTitle(string Id, string Title, string Kind, bool Watched, DateTimeOffset? At = null,
    int? Rating = null, int? Year = null, string? Original = null, string? Parent = null, string? Show = null,
    int? Season = null, int? Episode = null, string? Other = null, int? Count = null)
{
    public string Label => Kind == "episode" && Show is not null ? $"{Show} · 第 {Season} 季第 {Episode} 集" :
        Year is int year ? $"{Title}（{year}）" : Title;

    public int? SeasonNumber()
    {
        var match = Regex.Match(Title, @"第\s*([零一二两三四五六七八九十百0-9]+)\s*季|\bSeason\s+([0-9]+)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? RecentCaption.Number(match.Groups[1].Value + match.Groups[2].Value) : null;
    }
}

internal sealed record WatchPage(string Owner, int Total, WatchTitle[] Items, string? Cursor);
internal sealed record WatchList(string Owner, Dictionary<string, WatchTitle> Items);
internal sealed record WatchReceipt(string Id, bool Watched, int? Rating);
internal sealed record ExternalEpisode(string Id, int? Season, int? Episode, DateOnly? Date);
internal sealed record EpisodeIdPage(string Owner, string Parent, int Total, ExternalEpisode[] Items, string? Cursor);

internal sealed class WatchFailure(string message, bool halt = true, string code = "other") : Exception(message)
{
    public bool Halt { get; } = halt;
    public string Code { get; } = code;
}

// One isolated, sequential adapter per service and operation. No access tokens,
// cookies or free-form comments cross the JSON-lines boundary.
internal sealed class WatchService(RatingSite site) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private Process? worker;
    private long nextRead;

    private Process Start()
    {
        try
        {
            var start = McpProcess.WatchStartInfo(site);
            start.StandardInputEncoding = start.StandardOutputEncoding = new UTF8Encoding(false);
            var child = Process.Start(start) ?? throw new WatchFailure("无法启动" + site.Name() + "助手。");
            child.BeginErrorReadLine();
            return child;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new WatchFailure($"无法启动 {site.Name()} 助手，请按使用说明安装本地 MCP 及运行环境。");
        }
    }

    private async Task<T?> Request<T>(object command, CancellationToken stop, int titles = 1) where T : class
    {
        stop.ThrowIfCancellationRequested();
        var wait = nextRead - Environment.TickCount64;
        if (wait > 0) await Task.Delay((int)wait, stop);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(95));
        try
        {
            var child = worker ??= Start();
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(command, Json).AsMemory(), timeout.Token);
            var line = await child.StandardOutput.ReadLineAsync(timeout.Token);
            if (line is null) throw new EndOfStreamException();
            using var parsed = JsonDocument.Parse(line);
            var root = parsed.RootElement;
            if (root.Text("error") is { } code)
            {
                var reason = code switch
                {
                    "login" => "请重新登录。",
                    "account" => "账号与队列不符，请登录原账号再继续。",
                    "partial" => "分页不完整，保留上次结果。",
                    "limit" => "访问受限，请稍后再试或完成登录验证。",
                    "missing" => "无法取得指定条目的详情，未能核验。",
                    "mapping" => "条目编号、类型或分季信息与预览不符，请核对匹配。",
                    "verify" => "写入尚未确认，下次先回读。",
                    "schema" => "返回格式变化，已暂停。",
                    "network" => "连接中断，已保留进度。",
                    "batch" or "batch_item" => "分组写入未能全部核对，请切换为逐条核对。",
                    _ => "助手返回未知错误，已暂停。"
                };
                throw new WatchFailure(site.Name() + " · " + reason, code is not ("missing" or "mapping" or "verify"), code);
            }
            return root.GetProperty("data").Deserialize<T>(Json);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // A late reply from a timed-out command must never be used as the
            // next command's receipt. Reopen the helper on the next preflight.
            StopWorker();
            stop.ThrowIfCancellationRequested();
            throw new WatchFailure(site.Name() + " 助手连接中断或超时。", code: "network");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            StopWorker();
            throw new WatchFailure(site.Name() + " 返回不完整，请检查本地助手。", code: "schema");
        }
        finally { nextRead = Environment.TickCount64 + (site == RatingSite.Douban ? 1050 : 350 * titles); }
    }

    private sealed record Identity(string Owner);

    public async Task<string> OwnerAsync(CancellationToken stop)
    {
        var result = await Request<Identity>(new { op = "identity" }, stop);
        if (result?.Owner is not { Length: 64 } owner || !owner.All(char.IsAsciiHexDigitLower))
            throw new WatchFailure(site.Name() + " 未返回有效的账号标识。", code: "schema");
        return owner;
    }

    internal async Task<WatchList> ReadHistoryAsync(WatchList? previous, Action<string> progress, CancellationToken stop)
    {
        return await CollectAsync(site, previous, async (cursor, account) =>
        {
            var page = await Request<WatchPage>(new { op = "history", cursor, limit = 100, owner = account }, stop);
            return page ?? throw new WatchFailure("未返回观看记录。");
        }, progress);
    }

    // Only reuse an old tail when its overlap and total prove that the new prefix
    // fits. Deletions, changed ordering, or missing pages force a complete read.
    internal static async Task<WatchList> CollectAsync(RatingSite site, WatchList? previous,
        Func<string?, string?, Task<WatchPage>> read, Action<string> progress)
    {
        var items = new Dictionary<string, WatchTitle>();
        var cursors = new HashSet<string>();
        string? cursor = null, owner = null;
        int? total = null;
        var bad = new WatchFailure(site.Name() + " 分页不完整或读取时发生变化，请重新扫描。");
        do
        {
            var page = await read(cursor, owner);
            owner ??= page.Owner;
            total ??= page.Total;
            if (string.IsNullOrWhiteSpace(owner) || owner != page.Owner || total != page.Total || total < 0 ||
                page.Items is null || (page.Items.Length == 0 && total != 0)) throw bad;
            foreach (var item in page.Items)
            {
                bool ok = site == RatingSite.Imdb ? RatingSites.ImdbTitle(item.Id) is not null :
                    !string.IsNullOrEmpty(item.Id) && item.Id.All(char.IsAsciiDigit);
                if (!ok || !item.Watched || string.IsNullOrWhiteSpace(item.Title) ||
                    item.Rating is int rating && (rating < 1 || rating > site.Stars(10)) ||
                    !items.TryAdd(item.Id, item)) throw bad;
            }
            progress($"{site.Name()} · 已读取 {items.Count} / {total}");
            cursor = page.Cursor;
            if (cursor is null) break;
            if (items.Count >= total || !cursors.Add(cursor) || cursor.Length == 0) throw bad;
            if (previous is not null && previous.Owner == owner && page.Items.Length >= 5 &&
                page.Items.TakeLast(5).All(t => previous.Items.ContainsKey(t.Id)) &&
                previous.Items.Count + items.Keys.Count(k => !previous.Items.ContainsKey(k)) == total)
            {
                foreach (var old in previous.Items.Values) items.TryAdd(old.Id, old);
                break;
            }
        } while (true);
        if (items.Count != total) throw bad;
        return new(owner!, items);
    }

    public Task<WatchTitle?> DetailAsync(string id, string owner, CancellationToken stop) =>
        Request<WatchTitle>(new { op = site == RatingSite.Douban ? "detail" : "read", id, owner }, stop);

    public Task<WatchTitle?> SearchDoubanAsync(string imdb, string owner, CancellationToken stop) =>
        Request<WatchTitle>(new { op = "search", imdb, owner }, stop);

    public async Task<ExternalEpisode[]> EpisodesAsync(string id, string owner, CancellationToken stop)
    {
        var episodes = new Dictionary<string, ExternalEpisode>();
        var cursors = new HashSet<string>();
        var bad = new WatchFailure("IMDb 单集目录不完整。", false);
        int? total = null;
        string? cursor = null;
        do
        {
            var page = await Request<EpisodeIdPage>(new { op = "episodes", id, owner, cursor }, stop) ?? throw bad;
            total ??= page.Total;
            if (page.Owner != owner || page.Parent != id || page.Total != total || total < 0 ||
                page.Items is null || (page.Items.Length == 0 && total != 0)) throw bad;
            foreach (var item in page.Items)
                if (RatingSites.ImdbTitle(item.Id) is null || !episodes.TryAdd(item.Id, item)) throw bad;
            cursor = page.Cursor;
            if (cursor is not null && (episodes.Count >= total || cursor.Length == 0 || !cursors.Add(cursor))) throw bad;
        } while (cursor is not null);
        if (total != episodes.Count) throw bad;
        return episodes.Values.ToArray();
    }

    private static object WriteCommand(WatchOperation task, string owner) => new
    {
        op = "write", id = task.Id, owner, rating = task.Rating, @private = task.Private, add = task.AddWatch,
        kind = task.Media.Kind switch { Kind.Episode => "episode", Kind.Season => "series", _ => "movie" },
        expected = task.ExpectedImdb, count = task.ExpectedCount, parent = task.Link?.Series,
        season = task.Link?.Title.Season, episode = task.Link?.Title.Episode
    };

    private bool Confirmed(WatchOperation task, WatchReceipt? result) =>
        result is { Watched: true } && result.Id == task.Id &&
        (!task.Rating.HasValue || result.Rating.HasValue) &&
        (result.Rating is not int score || score >= 1 && score <= site.Stars(10));

    public async Task<WatchReceipt> WriteAsync(WatchOperation task, string owner, CancellationToken stop)
    {
        var result = await Request<WatchReceipt>(WriteCommand(task, owner), stop);
        if (result is null || !Confirmed(task, result))
            throw new WatchFailure(site.Name() + " 未确认写入，下次先回读。", false, "verify");
        return result;
    }

    public async Task<WatchReceipt[]> WriteWatchesAsync(WatchOperation[] tasks, string owner, CancellationToken stop)
    {
        var result = await Request<WatchReceipt[]>(new
        {
            op = "watches", owner, items = tasks.Select(task => WriteCommand(task, owner))
        }, stop, tasks.Length);
        if (result is null || result.Length != tasks.Length || !tasks.Zip(result, Confirmed).All(ok => ok))
            throw new WatchFailure("IMDb 分组回读不完整，请逐条核对。", code: "batch");
        return result;
    }

    private void StopWorker()
    {
        var child = worker;
        worker = null;
        if (child is null) return;
        try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        finally { child.Dispose(); }
    }

    public void Dispose() => StopWorker();
}
