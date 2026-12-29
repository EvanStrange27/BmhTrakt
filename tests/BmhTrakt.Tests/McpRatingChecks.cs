using System.Diagnostics;
using System.IO;
using BmhTrakt;

internal static partial class McpRatingChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        const string network = """{"ok":false,"error":{"command":"login","code":"NETWORK_ERROR","message":"private data"}}""";
        var problem = McpProcess.DoubanLoginError(network);
        check(problem?.Contains("网络") == true && !problem.Contains("private") &&
            McpProcess.DoubanLoginError(network.Replace("NETWORK_ERROR", "AUTH_REQUIRED")) is null,
            "Douban login maps network errors separately and does not echo account data");
        check(McpProcess.DoubanLoginError("请在浏览器完成登录") is null &&
            McpProcess.DoubanLoginError("{invalid") is null && McpProcess.DoubanLoginError(null) is null &&
            McpProcess.DoubanLoginError(network.Replace("login", "whoami")) is null,
            "Douban login ignores prompts, invalid lines and unrelated commands");
        check(McpProcess.DoubanLoginError(network.Replace("NETWORK_ERROR", "HTTP_ERROR")
            .Replace("private data", "Anti-bot challenge"))?.Contains("访问验证") == true,
            "Douban access challenges remain distinct from connection resets");

        var path = Environment.ProcessPath!;
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(McpRatingChecks).Assembly.Location);
        start.ArgumentList.Add("--mock-ratings");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var stop = limit.Token;
        await using var process = await McpProcess.OpenAsync(start, stop);
        var imdb = new McpRatings(RatingSite.Imdb, process.Client);
        var douban = new McpRatings(RatingSite.Douban, process.Client);
        check((await imdb.AccountAsync(stop)).Account == "IMDb 已登录" &&
            (await douban.AccountAsync(stop)).Account == "豆瓣已登录", "local stdio checks both accounts");
        check((await imdb.SearchAsync("Example", stop)).Single().Target == "https://www.imdb.com/title/tt1234567/" &&
            (await douban.SearchAsync("例子", stop)).Single().Title == "例子", "reads both MCP search shapes and UTF-8 titles");
        check((await imdb.MatchChoicesAsync("Example", Kind.Episode, stop)).Length == 0 &&
            (await imdb.MatchChoicesAsync("Example", Kind.Movie, stop)).Single().Detail.Contains("tt1234567") &&
            (await douban.MatchChoicesAsync("例子", Kind.Season, stop)).Single().Target == "https://movie.douban.com/subject/101/",
            "manual suggestions omit known IMDb type mismatches and retain Douban entries awaiting verification");

        const string movie = "https://www.imdb.com/title/tt1234567/";
        const string episode = "https://www.imdb.com/title/tt0000099/";
        const string doubanMovie = "https://movie.douban.com/subject/101/";
        const string doubanSeason = "https://movie.douban.com/subject/102/";
        const string comment = "举例：\n带引号 \"短评\"";
        check((await douban.IdentifyAsync(doubanMovie, Kind.Movie, stop)).Title == "例子" &&
            (await douban.IdentifyAsync(doubanSeason, Kind.Season, stop)).Type == "剧集", "MCP validates movie and season detail");

        int attempts = 0;
        void BeforeWrite() => attempts++;
        check(await imdb.ReadPersonalAsync(episode, Kind.Episode, stop) is null &&
            await douban.ReadPersonalAsync(doubanMovie, Kind.Movie, stop) is null, "both providers support a read-only lookup before selection");
        await imdb.PublishAsync(movie, Kind.Movie, 9, "", () => { }, BeforeWrite, stop);
        await imdb.PublishAsync(episode, Kind.Episode, 10, "", () => { }, BeforeWrite, stop);
        await imdb.PublishAsync(episode, Kind.Episode, 10, "", () => { }, BeforeWrite, stop);
        var existing = await imdb.PublishAsync(episode, Kind.Episode, 4, "", () => { }, BeforeWrite, stop);
        check(attempts == 2 && existing == 10 && (await imdb.ReadImdbAsync(episode, Kind.Episode, stop)).Stars == 10,
            "IMDb verifies movie and episode ratings and skips any existing score");
        bool wrongType = false;
        try { await imdb.PublishAsync(movie, Kind.Episode, 7, "", () => { }, BeforeWrite, stop); }
        catch (RatingTargetException) { wrongType = true; }
        check(wrongType && attempts == 2, "an IMDb movie cannot receive a vote intended for an episode");

        await douban.PublishAsync(doubanMovie, Kind.Movie, 5, comment, () => { }, BeforeWrite, stop);
        var original = await douban.PublishAsync(doubanMovie, Kind.Movie, 4, "另一条短评", () => { }, BeforeWrite, stop);
        await douban.PublishAsync(doubanSeason, Kind.Season, 3, "", () => { }, BeforeWrite, stop);
        var record = await process.Client.CallToolAsync("douban_record_get",
            new Dictionary<string, object?> { ["kind"] = "movie", ["id"] = "101" }, cancellationToken: stop);
        check(record.StructuredContent?.GetProperty("comment").GetString() == comment &&
            record.StructuredContent?.GetProperty("rating").GetInt32() == 5 && original == 5 && attempts == 2 &&
            await douban.ReadPersonalAsync(doubanSeason, Kind.Season, stop) == 3,
            "Douban supports season records and never replaces a prior rating or comment");
        bool failedRead = false;
        try { await douban.PublishAsync("https://movie.douban.com/subject/103/", Kind.Movie, 3, "", () => { }, BeforeWrite, stop); }
        catch (InvalidOperationException) { failedRead = true; }
        check(failedRead, "an incomplete Douban record cannot be treated as unrated");
        bool networkFailure = false;
        try { await douban.ReadPersonalAsync("https://movie.douban.com/subject/104/", Kind.Movie, stop); }
        catch (RatingToolException e)
        {
            networkFailure = e.State == "wait" && e.Message.Contains("网络") && !e.Message.Contains("hidden");
        }
        check(networkFailure, "a Douban profile connection failure does not ask the user to sign in again");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        void SimulateTimeout()
        {
            BeforeWrite();
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
        }
        bool cancelled = false;
        const string uncertain = "https://www.imdb.com/title/tt7654321/";
        try { await imdb.PublishAsync(uncertain, Kind.Movie, 8, "", () => { }, SimulateTimeout, timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { cancelled = true; }
        var previous = await imdb.PublishAsync(uncertain, Kind.Movie, 6, "", () => { }, BeforeWrite, stop);
        check(cancelled && attempts == 3 && previous == 8, "an uncertain submission is read back before any retry");
    }

    public static async Task LiveSmokeAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        foreach (var site in new[] { RatingSite.Imdb, RatingSite.Douban })
        {
            await using var process = await McpProcess.OpenAsync(site, limit.Token);
            var service = new McpRatings(site, process.Client);
            var state = await service.AccountAsync(limit.Token);
            var titles = await service.SearchAsync("Inception", limit.Token);
            if (titles.Count == 0) throw new InvalidOperationException($"{site.Name()} returned no titles.");
            Console.WriteLine($"{site.Name()}: {state.Network}, {state.Account}; {titles.Count} public results.");
        }
    }
}
