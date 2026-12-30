using BmhTrakt;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

internal static class ManualBatchChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        CheckStartup(check);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "batch.sqlite");
            var source = new Source();
            using var api = new Api();
            using var http = new HttpClient(api);
            using (var store = new LocalStore(path))
            {
                store.Set("client_id", "test");
                store.SetSecret("oauth", JsonSerializer.Serialize(new TraktToken("token", "refresh", DateTimeOffset.UtcNow.AddDays(1))));
                foreach (var (id, _) in api.Progress)
                    store.SetJson("title:" + Card(id, 0).TitleKey, new Media(Kind.Movie, id, $"Film {id}", 2020));
                var writes = new Dictionary<string, ResumeWrite>
                {
                    ["Movie:1"] = new(7.53), ["Movie:2"] = new(65), ["Movie:3"] = new(70)
                };
                store.SetJson("resume_writes", writes);
                var runner = new SyncRunner(store, source, new(store, http)) { Live = true };
                source.OnFailedWrite = () => api.Progress[4] = 50;
                var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var busy = runner.AccountOperationAsync(() => holding.Task.ContinueWith(_ => true), default);
                var scan = runner.RunAsync(ScanTrigger.Manual, default);
                check(!scan.IsCompleted, "one manual click waits for an existing operation");
                holding.SetResult();
                await busy;
                var result = await scan;
                check(result?.TraktHealth == SyncHealth.Healthy &&
                    api.Uploads.SequenceEqual([1, 4]) && api.Progress[1] == 9.19 && api.Progress[4] == 55,
                    "one manual scan uploads fresh local leaders including an interrupted save");
                check(source.Opened.SequenceEqual([2, 4, 5]) && source.Progress[2] == 80 && source.Progress[5] == 40,
                    "cloud leaders and missing local entries import, equal entries stay closed, a failed item does not stop the batch");
                check(store.GetJson<Dictionary<string, ResumeWrite>>("resume_writes")!.Values.All(w => w.Saved.HasValue) &&
                    store.Queue().Count == 0 && store.ReadDrafts().Count == 0, "all interrupted receipts resolved without ratings or backlog");
                var manual = runner.LastManual!;
                check(manual.Lines.Any(l => l.Contains("已上传 Trakt 9.19%")) && manual.Lines.Any(l => l.Contains("已上传 Trakt 55%")) &&
                    manual.Lines.Any(l => l.Contains("本轮重试")) && manual.Lines.Any(l => l.Contains("已保存 80%")),
                    "manual report includes confirmed results and the retry");
                var stored = store.Get("last_manual_scan");
                await runner.RunAsync(ScanTrigger.PlaybackExit, default);
                await runner.RunAsync(ScanTrigger.Scheduled, default);
                check(store.Get("last_manual_scan") == stored && source.Opened.Count == 3 && api.Uploads.Count == 2,
                    "background scans leave the manual report intact and cause no duplicate writes");
            }
            using var reopened = new LocalStore(path);
            check(new SyncRunner(reopened, source, new(reopened, http)).LastManual?.Lines.Count > 0,
                "last manual item results survive restarting");
        }
        finally { folder.Delete(true); }
    }

    private static void CheckStartup(Action<bool, string> check)
    {
        var closed = new ClientSnapshot(ClientActivity.Closed);
        var unknown = new ClientSnapshot(ClientActivity.Unknown);
        var windowless = unknown with { WindowlessPid = 101 };
        var delay = TimeSpan.FromSeconds(3);
        var startup = new RecentReader.ManualStartup(null);
        check(!startup.ShouldLaunch(windowless, default, false) && !startup.ShouldLaunch(windowless, delay, false) &&
            !startup.ShouldLaunch(unknown, delay, false), "a new or unidentified client gets time to initialize");
        check(startup.ShouldLaunch(closed, delay, false) && !startup.ShouldLaunch(closed, delay * 2, false),
            "a client exiting during preparation permits one cold start");

        startup = new RecentReader.ManualStartup(101);
        check(!startup.ShouldLaunch(windowless, default, false) &&
            !startup.ShouldLaunch(unknown, delay, false) &&
            !startup.ShouldLaunch(windowless with { WindowlessPid = 102 }, delay * 2, false) &&
            !startup.ShouldLaunch(new(ClientActivity.Library, 1), delay * 3, false) &&
            !startup.ShouldLaunch(new(ClientActivity.Playing, Player: 2), delay * 4, false),
            "windows, ambiguous observations and replacement processes prevent reactivation");
        check(!startup.ShouldLaunch(windowless, delay * 5, false) && startup.ShouldLaunch(windowless, delay * 6, false) &&
            !startup.ShouldLaunch(windowless, delay * 7, true) && !startup.ShouldLaunch(windowless, delay * 8, false),
            "only a persistent old windowless process triggers one activation with time for handoff");
        string? failure = null;
        try { startup.ShouldLaunch(windowless, delay * 9, false); }
        catch (InvalidOperationException error) { failure = error.Message; }
        check(failure?.Contains("101") == true && failure.Contains("退出"),
            "an unsuccessful activation identifies the blocking PID before the general timeout");

        startup = new RecentReader.ManualStartup(101);
        check(!startup.ShouldLaunch(windowless, default, false) && startup.ShouldLaunch(windowless, delay, false) &&
            !startup.ShouldLaunch(closed, delay * 2, true) && startup.ShouldLaunch(closed, delay * 3, false) &&
            !startup.ShouldLaunch(closed, delay * 4, false),
            "if both processes exit during handoff the same click can cold start once");
    }

    private static RecentItem Card(int id, double progress) => new($"Film {id}", 2020, null, null, progress);

    private sealed class Source : IRecentSource
    {
        public Dictionary<int, double> Progress { get; } = new() { [1] = 9.19, [2] = 20, [3] = 70 };
        public List<int> Opened { get; } = [];
        public Action? OnFailedWrite;
        public ReadResult Read(ScanTrigger trigger, CancellationToken stop, bool backgroundOnly = false) =>
            new(true, "OK", Progress.Select(p => Card(p.Key, p.Value)).ToArray());

        public Task<VerifiedResume> WriteResumeAsync(CloudPause cloud, ScanTrigger trigger,
            Func<CancellationToken, Task<string[]>> aliases, Func<bool> live, Action opening, uint? input, CancellationToken stop)
        {
            opening();
            var id = cloud.Media.Id;
            Opened.Add(id);
            if (id == 4)
            {
                Progress[id] = 55;
                OnFailedWrite!();
                throw new IOException("unconfirmed seek");
            }
            Progress[id] = cloud.Progress;
            return Task.FromResult(new VerifiedResume(Card(id, cloud.Progress), false));
        }
    }

    private sealed class Api : HttpMessageHandler
    {
        public Dictionary<int, double> Progress { get; } = new() { [1] = 7.53, [2] = 80, [3] = 70, [4] = 60, [5] = 40 };
        public List<int> Uploads { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            object body;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/sync/last_activities": body = new { episodes = new { watched_at = "2026-01-01T00:00:00Z" } }; break;
                case "/sync/history/episodes": body = Array.Empty<object>(); break;
                case "/sync/playback/movies":
                    body = Progress.Select(p => new { type = "movie", progress = p.Value,
                        movie = new { title = $"Film {p.Key}", year = 2020, ids = new { trakt = p.Key, tmdb = 10 + p.Key } } });
                    break;
                case "/sync/playback/episodes": body = Array.Empty<object>(); break;
                case "/scrobble/pause":
                    using (var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(stop)))
                    {
                        var id = doc.RootElement.GetProperty("movie").GetProperty("ids").GetProperty("trakt").GetInt32();
                        Progress[id] = doc.RootElement.GetProperty("progress").GetDouble();
                        Uploads.Add(id);
                    }
                    body = new { action = "pause" };
                    break;
                default: throw new InvalidOperationException(request.RequestUri.AbsolutePath);
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
        }
    }
}
