using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BmhTrakt;
using BmhTrakt.Agent;
using Velopack;
using Velopack.Locators;

internal static class AgentChecks
{
    private static Request Call(string name, object? args = null) => new(name,
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args ?? new { }))!);

    public static void CheckCommands(TrayApp app, LocalStore store, Action<bool, string> check)
    {
        Reply Run(string name, object? args = null) => app.HandleCommandAsync(Call(name, args)).GetAwaiter().GetResult();
        store.Set("client_id", "hidden-client-id");
        store.SetJson("service:Trakt", new ServiceCheck("可达", "已授权 · hidden-user", DateTimeOffset.Now));
        store.SetJson("mcp-service:IMDb", new ServiceCheck("hidden-path", "登录状态待验证", DateTimeOffset.Now));
        var existing = new Draft(new(Kind.Movie, 901, "已有评分"), Comment: "hidden-comment", ImdbDone: true, ImdbStars: 8);
        store.SaveDraft(existing);
        store.SetJson("rating_history", new RatingHistory("m", "e", new() { [existing.Media.Key] = DateTimeOffset.UtcNow }));
        var status = Run("status");
        check(status.Ok && status.Data!.Value.GetProperty("pid").GetInt32() == Environment.ProcessId &&
            status.Data.Value.GetProperty("mode").GetString() == "preview" &&
            status.Data.Value.GetProperty("pending").GetProperty("ratings").GetInt32() == 1,
            "the agent reads running process and pending counts without changing preview mode");
        var ratings = Run("ratings_list");
        var digest = new string('1', 64);
        check(Call("sync_backfill", new { mode = "live" }).Validate() is not null &&
            Call("sync_backfill", new { mode = "live", key = "Episode:1" }).Validate() is not null &&
            Call("sync_backfill", new { mode = "preview", key = "Episode:1", plan = digest }).Validate() is not null &&
            Run("sync_backfill", new { mode = "live", key = "Episode:1", plan = digest }).Code == "preview_mode" &&
            Run("sync_backfill", new { mode = "preview" }).Data!.Value.Number("total") == 0,
            "only an approved series plan and a live tray can commit earlier episodes");
        check(ratings.Data!.Value.GetProperty("items")[0].GetProperty("targets")[0].GetProperty("stars").GetInt32() == 8 &&
            !JsonSerializer.Serialize(new[] { ratings, status, Run("services") }).Contains("hidden-"),
            "agent output contains actual scores without tokens, usernames or review text");
        check(Run("sync", new { mode = "live" }).Code == "mode_mismatch" &&
            Run("ratings_check", new { key = existing.Media.Key }).Code == "preview_mode" &&
            Run("ratings_check", new { key = "Movie:999" }).Code == "not_found" && store.Queue().Count == 0,
            "sync cannot escalate preview mode and rating lookups require a pending item");
        check(Run("schedule_set", new { minutes = 17, enabled = false }).Ok &&
            store.Get("scan_enabled") == "0" && store.Get(ScanSchedule.IntervalKey) == "17" &&
            Run("schedule_set", new { minutes = -1 }).Code == "invalid_arguments",
            "the agent applies validated schedule settings in the running app");
        check(Run("update_check").Code == "not_installed", "a development copy cannot install updates");
        var card = new RecentItem("示例电影", 2025, null, null, 42);
        var matches = new PendingMatches(store);
        matches.Observe([card], [card]);
        var key = card.Key;
        check(Run("matches_delete").Code == "invalid_arguments" &&
            Run("matches_delete", new { key }).Ok && Run("matches_delete", new { key }).Code == "not_found" &&
            Run("matches_candidates", new { key }).Code == "not_found" &&
            Run("matches_set", new { key, trakt = "1" }).Code == "not_found" &&
            Run("matches_list").Data!.Value.Number("total") == 0 &&
            Run("status").Data!.Value.Prop("pending").Number("matches") == 0 &&
            Run("matches_list", new { deleted = true }).Data!.Value.Prop("items")[0].Text("key") == key &&
            Run("matches_restore", new { key }).Ok && Run("matches_candidates", new { key, show = 42 }).Code == "invalid_selection" &&
            Run("matches_candidates", new { key, show = 42, query = "other" }).Code == "invalid_arguments" &&
            matches.Read().Single().Item == card && store.Queue().Count == 0, "agent delete and restore change only the local pending list");
        matches.Observe([card], []);
        var cross = Run("watch_status");
        check(cross.Ok && !cross.Data!.Value.GetProperty("automatic").GetBoolean() &&
            !cross.Data.Value.GetProperty("busy").GetBoolean() &&
            cross.Data.Value.GetProperty("total").GetInt32() == 0 &&
            Run("watch_list", new { filter = "pending" }).Data!.Value.GetProperty("items").GetArrayLength() == 0 &&
            !JsonSerializer.Serialize(cross).Contains("hidden-"), "watch MCP starts idle and reveals no account details");
        check(Call("watch_scan", new { resolve = false }).Validate() is null &&
            !cross.Data!.Value.GetProperty("canRestore").GetBoolean() &&
            Run("watch_restore").Code == "no_preview" &&
            Run("watch_dismiss", new { key }).Code == "no_preview" && Run("watch_list", new { filter = "deleted" }).Ok &&
            Run("watch_suggestions", new { key, target = "trakt" }).Code == "no_preview" &&
            Run("watch_suggestions", new { key, target = "douban", show = 1 }).Code == "invalid_arguments" &&
            Run("watch_restore", new { owner = "untrusted" }).Code == "invalid_arguments" &&
            Call("watch_list", new { filter = "review" }).Validate() is null &&
            Run("watch_episodes").Code == "no_preview" &&
            Run("watch_repair").Code == "no_preview" &&
            Run("watch_repair", new { mode = "live" }).Code == "invalid_arguments" &&
            Call("open", new { view = "watch" }).Validate() is null &&
            Run("watch_scan", new { mode = "live" }).Code == "invalid_arguments" &&
            Run("watch_list", new { filter = "untrusted" }).Code == "invalid_arguments" &&
            Run("watch_scan", new { resolve = "true" }).Code == "invalid_arguments",
            "watch scans validate arguments and cannot authorize submission");
        var plan = new string('a', 64);
        check(Run("watch_plan", new { target = "imdb", scope = "queued" }).Code == "no_preview" &&
            Run("watch_apply", new { target = "imdb", scope = "queued", mode = "live", plan }).Code == "mode_mismatch" &&
            Run("watch_apply", new { target = "imdb", scope = "review", mode = "live" }).Code == "invalid_arguments" &&
            Run("watch_apply", new { target = "all", scope = "pending", mode = "live", plan }).Code == "invalid_arguments" &&
            Run("watch_apply", new { target = "imdb", scope = "queued", mode = "live", plan = "partial" }).Code == "invalid_arguments" &&
            Run("watch_confirm", new { plan }).Code == "no_preview" &&
            Run("watch_candidates").Code == "no_preview" && Run("watch_login", new { target = "all" }).Code == "invalid_arguments" &&
            Run("watch_list", new { filter = "deferred" }).Ok, "watch submissions require a single destination, explicit plan and live mode");
    }

    private static async Task CheckUpdatesAsync(string root, Action<bool, string> check, CancellationToken stop)
    {
        const string appId = "BmhTrakt.Desktop", version = "1.4.1";
        var feed = Directory.CreateDirectory(Path.Combine(root, "feed")).FullName;
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var name = $"{appId}-{version}-full.nupkg";
        var path = Path.Combine(feed, name);
        using (var package = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var manifest = new StreamWriter(package.CreateEntry(appId + ".nuspec").Open());
            manifest.Write($"<package><metadata><id>{appId}</id><version>{version}</version><authors>Test</authors><description>Test update</description></metadata></package>");
        }
        var bytes = File.ReadAllBytes(path);
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        var target = new
        {
            PackageId = appId, Version = version, Type = "Full", FileName = name, Size = bytes.Length,
            SHA1 = Convert.ToHexString(SHA1.HashData(bytes)), SHA256 = digest
        };
        File.WriteAllText(Path.Combine(feed, "releases.win.json"), JsonSerializer.Serialize(new { Assets = new[] { target } }));
        var busy = false;
        var restarts = 0;
        Task<Reply> Run(string command, object? args = null)
        {
            var locator = new TestVelopackLocator(appId, "1.4.0", packages, null);
            var manager = new UpdateManager(feed, new UpdateOptions { ExplicitChannel = "win" }, locator);
            return TrayApp.RunUpdateAsync(Call(command, args), manager, packages,
                () => busy, _ => { }, _ => restarts++, stop);
        }
        var pin = new { version, sha256 = digest };
        var cached = Path.Combine(packages, name);
        var available = await Run("update_check");
        check(available.Code == "available" && available.Data!.Value.GetProperty("sha256").GetString() == digest &&
            (await Run("update_install", new { version = "1.4.2" })).Code == "version_mismatch" &&
            (await Run("update_install", new { version, sha256 = new string('0', 64) })).Code == "checksum_mismatch" &&
            (await Run("update_apply", pin)).Code == "not_downloaded" && !File.Exists(cached),
            "a real Velopack feed can be checked without downloading and mismatched pins block installation");
        check((await Run("update_download", pin)).Code == "downloaded" && File.Exists(cached) && restarts == 0,
            "a separate download verifies the full package without restarting");
        busy = true;
        check((await Run("update_install", pin)).Code == "busy" && restarts == 0,
            "a busy tray retains its verified update for later");
        busy = false;
        check((await Run("update_apply", pin)).Code == "restarting" && restarts == 1,
            "a new updater instance can verify and apply the downloaded package when idle");
        using (var archive = ZipFile.Open(cached, ZipArchiveMode.Update)) archive.CreateEntry("changed");
        check((await Run("update_apply", pin)).Code == "checksum_mismatch" && restarts == 1,
            "a changed package is rejected before requesting a restart");
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        check(Call("open", new { view = "rating" }).Validate() is not null &&
            Call("open", new { view = "rating", key = "Movie:1" }).Validate() is null &&
            Call("schedule_set").Validate() is not null && Call("ratings_list", new { limit = 101 }).Validate() is not null &&
            Call("update_install", new { version = "latest" }).Validate() is not null &&
            Call("update_install", new { version = "1.0.2", url = "https://example.org" }).Validate() is not null,
            "requests are strictly typed with no arbitrary update source or unbounded pages");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var stop = timeout.Token;
        var name = "BmhTrakt-test-" + Guid.NewGuid().ToString("N");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = AgentServer.RunAsync(name, req => Task.FromResult(req.Command == "quit"
            ? Reply.Success(new { }, "quitting") : Reply.Success(new { message = "中文条目" })), () => done.TrySetResult(), stop);
        async Task<Reply> Send(Request request)
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, Wire.Options);
            await pipe.ConnectAsync(stop);
            await Wire.WriteAsync(pipe, request, Wire.RequestLimit, stop);
            var reply = await Wire.ReadAsync<Reply>(pipe, Wire.ResponseLimit, stop);
            if (reply.Code == "quitting")
            {
                check(!done.Task.IsCompleted, "shutdown waits for the caller to receive the response");
                await pipe.WriteAsync(new byte[] { 1 }, stop);
            }
            return reply;
        }
        try
        {
            using (var invalid = new NamedPipeClientStream(".", name, PipeDirection.InOut, Wire.Options))
            {
                await invalid.ConnectAsync(stop);
                await invalid.WriteAsync(BitConverter.GetBytes(int.MaxValue), stop);
                check((await Wire.ReadAsync<Reply>(invalid, Wire.ResponseLimit, stop)).Code == "invalid_request",
                    "oversized frames are rejected before allocation");
            }
            var calls = await Task.WhenAll(Send(Call("status")), Send(Call("status")), Send(Call("unlisted")));
            check(calls[0].Data!.Value.GetProperty("message").GetString() == "中文条目" && calls[1].Ok &&
                calls[2].Code == "invalid_arguments", "parallel pipe requests are independent and validated at the tray");
            await Send(Call("quit"));
            await done.Task.WaitAsync(stop);
            var path = Path.Combine(AppContext.BaseDirectory, "bmhtrakt-cli.exe");
            using var cli = Process.Start(new ProcessStartInfo(path, "update install --version latest")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
            })!;
            var stdout = await cli.StandardOutput.ReadToEndAsync(stop);
            await cli.WaitForExitAsync(stop);
            check(cli.ExitCode == 2 && JsonSerializer.Deserialize<Reply>(stdout, Wire.Json)?.Code == "invalid_arguments",
                "the shipped CLI emits JSON and exits with a usage error before IPC");
            await using var mcp = await McpProcess.OpenAsync(new ProcessStartInfo(path, "mcp")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            }, stop);
            var tools = await mcp.Client.ListToolsAsync(cancellationToken: stop);
            check(tools.Count == Command.All.Length && tools.Any(t => t.Name == "bmhtrakt_status") &&
                tools.Any(t => t.Name == "bmhtrakt_matches_delete" && t.ProtocolTool.Annotations?.DestructiveHint == true) &&
                tools.Any(t => t.Name == "bmhtrakt_matches_candidates" && t.ProtocolTool.Annotations?.ReadOnlyHint == true) &&
                tools.Any(t => t.Name == "bmhtrakt_update_install"), "stdio MCP exposes the same operations as the CLI");
            var rejected = await mcp.Client.CallToolAsync("bmhtrakt_update_apply", new Dictionary<string, object?>(), cancellationToken: stop);
            check(rejected.IsError == true && rejected.StructuredContent?.GetProperty("code").GetString() == "invalid_arguments",
                "MCP rejects an unpinned update with a structured error");
            var temp = Directory.CreateTempSubdirectory("BmhTrakt-agent-");
            try
            {
                await CheckUpdatesAsync(temp.FullName, check, stop);
                var src = Path.Combine(temp.FullName, "fixture");
                await File.WriteAllTextAsync(src, "one", stop);
                var dir = Path.Combine(temp.FullName, "agent");
                AgentInstall.Install(path, dir);
                var installed = Path.Combine(dir, "bmhtrakt-cli.exe");
                foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory))
                {
                    var nameOnly = Path.GetFileName(file);
                    if (nameOnly.StartsWith("bmhtrakt-cli.") && nameOnly != "bmhtrakt-cli.exe" ||
                        file.EndsWith(".dll") && (nameOnly.StartsWith("System.") || nameOnly.StartsWith("Microsoft.Extensions.") ||
                            nameOnly.StartsWith("ModelContextProtocol.")))
                        File.Copy(file, Path.Combine(dir, nameOnly));
                }
                await using (var session = await McpProcess.OpenAsync(new ProcessStartInfo(installed, "mcp")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                }, stop))
                {
                    AgentInstall.Install(path, dir);
                    AgentInstall.Install(src, dir);
                    await File.WriteAllTextAsync(src, "two", stop);
                    AgentInstall.Install(src, dir);
                    check(File.ReadAllText(installed) == "two" &&
                        (await session.Client.ListToolsAsync(cancellationToken: stop)).Count == Command.All.Length,
                        "the stable CLI copy can be upgraded twice while a previous MCP session remains connected");
                }
                var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(src)));
                var request = Call("update_install", new { version = "1.4.1", sha256 = hash.ToLowerInvariant() });
                check(TrayApp.CheckTarget(request, "1.4.1", hash) is null &&
                    TrayApp.CheckTarget(request, "1.4.2", hash)?.Code == "version_mismatch" &&
                    TrayApp.CheckTarget(request, "1.4.1", new string('0', 64))?.Code == "checksum_mismatch" &&
                    await TrayApp.VerifyPackageAsync(src, 3, hash, stop) &&
                    !await TrayApp.VerifyPackageAsync(src, 4, hash, stop) &&
                    !await TrayApp.VerifyPackageAsync(src, 3, new string('0', 64), stop),
                    "version and SHA pins, download length and full package digest must all match");
            }
            finally { temp.Delete(true); }
        }
        finally { timeout.Cancel(); await server.WaitAsync(TimeSpan.FromSeconds(4)); }
    }
}
