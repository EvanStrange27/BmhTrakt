using System.Net;
using System.IO;
using System.Text;
using System.Text.Json;
using BmhTrakt;

if (args is ["--mock-ratings"]) { await McpRatingChecks.ServeAsync(); return; }
if (args is ["--mcp-smoke"]) { await McpRatingChecks.LiveSmokeAsync(); return; }
if (args is ["--notification-smoke"]) { await RatingNoticeChecks.RunLiveAsync(); return; }
if (args is ["--watch-read-smoke"]) { await WatchChecks.ReadOnlyAsync(); return; }
if (args is ["--watch-layout", var folder]) { await WatchUiChecks.RenderAsync(folder); return; }

var checks = 0;
var now = DateTimeOffset.Parse("2026-12-01T00:00:00Z");
var first = Episode(1, 1, 1);
var three = Episode(3, 1, 3);
var four = Episode(4, 1, 4);
var five = Episode(5, 1, 5) with { EpisodeType = "season_finale" };
var six = Episode(6, 2, 1);
var future = Episode(7, 2, 2) with { Aired = now.AddDays(1) };
var catalog = new ShowCatalog(true, [first, three, four, five, six, future]);
var catalogs = new Dictionary<int, ShowCatalog> { { 100, catalog } };
var movie = new Media(Kind.Movie, 11, "Film", 2026, Imdb: "tt1234567");
var season = SyncRules.SeasonInvitation(five)!;

Check(RecentCaption.Parse(["18:10/35:00", "示例剧甲 第一季 第1集"], 50) is
    { Season: 1, Episode: 1, Title: "示例剧甲", Progress: > 50 }, "Chinese season, precise playback time");
Check(RecentCaption.Parse(["19:58/20:00", "示例剧乙 第9集 示例集名"], 99) is
    { Season: null, Episode: 9, Title: "示例剧乙" }, "episode with no visible season");
Check(RecentCaption.Parse(["Film（2026）", "17:00/20:00"], 84) is
    { Year: 2026, Episode: null, Progress: 85 }, "movie year and exact completion");
Check(RecentCaption.Parse(["Film", "00:00/00:00"], 22)?.Progress == 22, "fallback to accessible percentage");
Check(SyncRules.Threshold(movie, null, now) == 85, "movie threshold");
Check(SyncRules.Threshold(three, catalog, now) == 85, "normal episode threshold");
Check(SyncRules.Threshold(five, catalog, now) == 70, "season finale threshold");
Check(SyncRules.Threshold(six, catalog, now) == 70, "latest aired episode threshold excludes future episodes");
Check(SyncRules.Threshold(future with { EpisodeType = "series_finale" }, catalog, now) == 70, "series finale threshold");
Check(SyncRules.SeasonInvitation(six) is null && season is { Kind: Kind.Season, Season: 1, Id: 201 },
    "only real finales create exact season targets");
Check(SyncRules.DoubanStars(1) == 1 && SyncRules.DoubanStars(2) == 1 &&
    SyncRules.DoubanStars(9) == 5 && SyncRules.DoubanStars(10) == 5, "Douban rounding");
Check(RatingSites.For(Kind.Movie).SequenceEqual([RatingSite.Imdb, RatingSite.Douban]) &&
    RatingSites.For(Kind.Episode).SequenceEqual([RatingSite.Trakt, RatingSite.Imdb]) &&
    RatingSites.For(Kind.Season).SequenceEqual([RatingSite.Trakt, RatingSite.Douban]), "one score fans out to the correct kinds");
Check(Enumerable.Range(1, 10).All(score => RatingSite.Imdb.Stars(score) == score &&
    RatingSite.Trakt.Stars(score) == score && RatingSite.Douban.Stars(score) == (score + 1) / 2), "all ten shared scores");
Check(RatingSite.Douban.Subject("https://movie.douban.com/subject/123/?from=search") == "https://movie.douban.com/subject/123/" &&
    RatingSite.Douban.Subject("https://movie.douban.com:9000/subject/123/") == null &&
    RatingSite.Imdb.Subject("https://www.imdb.com.example/title/tt1234567/") == null &&
    RatingSite.Imdb.Subject("https://www.imdb.com/title/tt1234567/episodes/") == null, "exact official subject URLs only");
Check(!Compare(movie, 84.99).Single().Watched && Compare(movie, 85).Single().Watched, "85 boundary");
Check(!Compare(five, 69.99).Single().Watched && Compare(five, 70).Single().Watched, "70 boundary");

Check(RecentReader.ReadCliData("{\"success\":true,\"data\":{}}\r\n{\"success\":true,\"data\":{\"count\":2}}\n", 0)
    .Number("count") == 2, "CLI auto-start prelude does not hide the command result");
foreach (var sample in new[] { movie, four })
{
    var cloud = new CloudPause(sample, 11, 62.5);
    Check(ResumeRules.Decide(cloud, 14, null) == ResumeAction.Import &&
        ResumeRules.Decide(cloud, null, null) == ResumeAction.Import, "cloud leads or local has never played " + sample.Kind);
    Check(ResumeRules.Decide(cloud, 75, null) == ResumeAction.Export &&
        ResumeRules.Decide(cloud, 62.501, null) == ResumeAction.Equal, "local leads or Trakt rounded " + sample.Kind);
    var receipt = new ResumeWrite(62.5, 62.48);
    Check(ResumeRules.Decide(cloud, 62.48, receipt) == ResumeAction.Equal &&
        ResumeRules.Decide(cloud, null, receipt) == ResumeAction.Equal, "verified import does not reopen a hidden card " + sample.Kind);
    Check(ResumeRules.Decide(cloud with { Progress = 70 }, 62.48, receipt) == ResumeAction.Import,
        "new cloud progress after import " + sample.Kind);
}
var imports = new Dictionary<string, ResumeWrite> { [five.Key] = new(90, 89.98) };
Check(ResumeRules.Compare([new(three, 12)], [new(five, 89.98)], catalogs, now, imports).Count == 0,
    "importing a finale creates no watch, skipped episodes or ratings");
imports[five.Key] = new(90);
Check(ResumeRules.Compare([new(three, 12)], [new(five, 2)], catalogs, now, imports).Count == 0,
    "interrupted import does not finish preceding episodes");
Check(ResumeRules.Decide(new(five, 123, 90), 90, imports[five.Key]) == ResumeAction.Equal,
    "a fresh matching reading resolves a failed seek");
imports[five.Key] = new(90, 89.98);
Check(ResumeRules.Compare([new(five, 89.98)], [new(five, 95)], catalogs, now, imports).Single().Watched,
    "genuine progress beyond a verified import still counts");

var jump = SyncRules.Compare([new(three, 42)], [new(six, 18), new(three, 42)], catalogs, now);
Check(jump.Where(item => item.Watched).Select(item => item.Media.Id).Order().SequenceEqual([3, 4, 5]), "cross-season jump includes prior endpoint");
Check(jump.Single(item => item.Media.Id == 6) is { Watched: false, Progress: 18 }, "new endpoint uses its progress");
var adjacent = SyncRules.Compare([new(three, 42)], [new(four, 18)], catalogs, now);
Check(adjacent.Count == 2 && adjacent.Single(c => c.Media == three) is { Watched: true, Inferred: true } &&
    adjacent.Single(c => c.Media == four) is { Watched: false, Progress: 18 }, "starting the next episode completes only the previous one");
Check(SyncRules.Compare([new(three, 42)], [new(four, 0)], catalogs, now).Count == 0, "an unstarted next episode cannot complete the previous one");
var directCompletions = SyncRules.Compare([new(three, 42)], [new(four, 85), new(three, 93)], catalogs, now);
Check(directCompletions.Count == 2 && directCompletions.All(c => c.Watched && !c.Inferred),
    "an observed completion takes precedence over an inferred one");
Check(SyncRules.Compare([new(six, 30)], [new(three, 18)], catalogs, now).All(item => !item.Watched), "rewinding infers nothing");
var earlier = ResumeRules.Compare(null, [new(six, 2.2)], catalogs, now, []);
Check(earlier.Select(c => c.Media.Id).SequenceEqual([1, 3, 4, 5]) && earlier.All(c => c.Inferred && c.Watched),
    "first snapshot backfills regular episodes across seasons, leaving current progress alone");
Check(ResumeRules.Compare(null, [new(three, 2.2), new(first, 100)], catalogs, now, [])
    is [{ Media.Id: 1, Inferred: true }], "another finished card on the initial snapshot cannot hide an earlier episode");
Check(ResumeRules.Compare(null, [new(three, 0)], catalogs, now, []).Count == 0 &&
    ResumeRules.Compare([new(three, 0)], [new(three, 0.2)], catalogs, now, []) is [{ Media.Id: 1, Inferred: true }],
    "first positive progress after a zero card backfills even below the pause threshold");
Check(ResumeRules.Compare(null, [new(three, 2.2)], catalogs, now, new() { [three.Key] = new(2.2, 2.2) }).Count == 0 &&
    ResumeRules.Compare(null, [new(three, 2.2)], catalogs, now, new() { [three.Key] = new(40) }).Count == 0,
    "a verified or interrupted cloud import cannot trigger first-read backfill");
Check(ResumeRules.Compare(null, [new(first, 12), new(movie, 99)], catalogs, now, []).Count == 0 &&
    ResumeRules.Compare(null, [new(future, 50)], catalogs, now, []).Count == 0 &&
    ResumeRules.Compare(null, [new(three with { Season = 0 }, 99)], catalogs, now, []).Count == 0,
    "no inference on movies, premieres, unaired titles or specials");
Check(ResumeRules.Compare([], [new(three, 2.2)], catalogs, now, [], new HashSet<int> { 100 })
    is [{ Media.Id: 3, Watched: false }], "returning shows are not treated as first encounters");

var (firstFailure, firstNotice, _) = new SyncIncident().Observe(SyncHealth.TransferFailure);
var (held, skippedNotice, _) = firstFailure.Observe(SyncHealth.Unknown);
var (secondFailure, secondNotice, _) = held.Observe(SyncHealth.TransferFailure);
Check(!firstNotice && !skippedNotice && secondNotice, "transient and deferred rounds do not alert until two failures");
var sentIncident = secondFailure with { Notified = true };
Check(!sentIncident.Observe(SyncHealth.TransferFailure).ShowIssue, "a reported issue does not keep notifying");
var (cleared, _, recovered) = sentIncident.Observe(SyncHealth.Healthy);
Check(recovered && !cleared.Observe(SyncHealth.Healthy).ShowRecovery, "recovery is reported once");
Check(new SyncIncident().Observe(SyncHealth.AuthorizationRequired).ShowIssue, "missing authorization needs immediate attention");

var monitor = new System.Drawing.Rectangle(0, 0, 1920, 1080);
var secondMonitor = new System.Drawing.Rectangle(-2560, 0, 2560, 1440);
Check(AutoBlackScreen.CoversAllDisplays([monitor, secondMonitor], [secondMonitor, monitor]),
    "AutoBlack confirms darkness when its covers match all physical displays");
Check(!AutoBlackScreen.CoversAllDisplays([monitor, secondMonitor], [monitor]) &&
    !AutoBlackScreen.CoversAllDisplays([], []), "partial or unknown monitor coverage cannot open BaoMiHua");
Check(RecentReader.AutoBlackWait(AutoBlackState.Black) is null &&
    RecentReader.AutoBlackWait(AutoBlackState.Bright) is not null &&
    RecentReader.AutoBlackWait(AutoBlackState.Unavailable) is not null, "automatic recovery requires a confirmed AutoBlack blackout");

Check(RecentReader.ReadInterruption(ScanTrigger.Scheduled, true, 41, 41, true, true) is null,
    "automatic window placement changes during a scheduled read cannot establish user input");
Check(RecentReader.ReadInterruption(ScanTrigger.Scheduled, true, 41, 42, true, false) is not null &&
    RecentReader.ReadInterruption(ScanTrigger.Scheduled, true, 41, 42, false, false) is null &&
    RecentReader.ReadInterruption(ScanTrigger.Scheduled, true, 41, 42, false, true) is not null,
    "yield on new client input or a concurrent move, allow unrelated input");
Check(RecentReader.ReadInterruption(ScanTrigger.Scheduled, false, 41, 41, true, false) is not null &&
    RecentReader.ReadInterruption(ScanTrigger.Scheduled, true, null, null, true, false) is not null,
    "closed windows and unknown input cannot pass the ownership check");
Check(RecentReader.ReadInterruption(ScanTrigger.Manual, true, 41, 42, true, true) is null &&
    RecentReader.ReadInterruption(ScanTrigger.Manual, true, null, null, true, false) is null &&
    RecentReader.ReadInterruption(ScanTrigger.Manual, false, 41, 42, true, true) is not null,
    "manual reads ignore foreground input and placement changes but require a valid window");
Check(RecentReader.ReadInterruption(ScanTrigger.PlaybackExit, true, 41, 42, true, false) is not null,
    "playback-exit reads still yield to input in BaoMiHua");
Check(RecentReader.WriteInputInterruption(ScanTrigger.Manual, 41, 42, 43) is null &&
    RecentReader.WriteInputInterruption(ScanTrigger.Manual, null, null, 43) is null,
    "manual resume writes proceed across new, recent, or unavailable input timestamps");
foreach (var automatic in new[] { ScanTrigger.Scheduled, ScanTrigger.PlaybackExit })
    Check(RecentReader.WriteInputInterruption(automatic, 41, 42, 3000) is not null &&
        RecentReader.WriteInputInterruption(automatic, 41, 41, 43) is not null &&
        RecentReader.WriteInputInterruption(automatic, null, null, 3000) is not null &&
        RecentReader.WriteInputInterruption(automatic, 41, 41, 3000) is null,
        $"{automatic} resume writes require known, unchanged, idle input");
var schedule = new ScanSchedule();
Check(ScanSchedule.DefaultMinutes == 60 && ScanSchedule.TryMinutes(" 45 ", out var minutes) && minutes == 45
    && new[] { "", "0", "-1", "1.5", "2147483648" }.All(value => !ScanSchedule.TryMinutes(value, out _)),
    "scan interval defaults to an hour and only accepts positive whole minutes");
schedule.ResetInterval(60, 1_000);
Check(!schedule.TakeScheduled(60, 3_600_999) && schedule.TakeScheduled(60, 3_601_000),
    "default schedule waits a full hour");
schedule.ResetInterval(1, 4_000_000);
Check(!schedule.TakeScheduled(1, 4_059_999) && schedule.TakeScheduled(1, 4_060_000),
    "saving replaces the prior deadline immediately");
schedule.ResetInterval(int.MaxValue, 5_000_000);
Check(schedule.UntilScheduled(5_000_000) == TimeSpan.FromHours(12) && !schedule.TakeScheduled(int.MaxValue, 5_000_001),
    "large intervals stay representable without overflowing the WPF timer");
schedule.Observe(ClientActivity.Library, 0);
Check(!schedule.HasPlaybackRequest, "seeing the library without previous playback does not request a scan");
schedule.Observe(ClientActivity.Playing, 100);
schedule.Observe(ClientActivity.Playing, 200);
schedule.Observe(ClientActivity.Unknown, 300);
Check(!schedule.HasPlaybackRequest, "continued playback and uncertain window transitions do not enter the queue");
schedule.Observe(ClientActivity.Library, 400);
schedule.Observe(ClientActivity.Library, 500);
Check(schedule.ReadyPlayback(ClientActivity.Library, 2_399) is null &&
    schedule.ReadyPlayback(ClientActivity.Library, 2_400) == 1 &&
    schedule.ReadyPlayback(ClientActivity.Unknown, 2_500) is null, "exit waits two seconds and repeated events share a request");
schedule.Observe(ClientActivity.Playing, 2_600);
Check(schedule.ReadyPlayback(ClientActivity.Playing, 2_800) is null, "new playback defers the previous request");
schedule.Observe(ClientActivity.Closed, 3_000);
schedule.FinishPlayback(1, 4_000, true, false);
Check(schedule.ReadyPlayback(ClientActivity.Closed, 5_000) == 2,
    "client exit during an older scan stays queued even when that scan succeeds");
schedule.FinishPlayback(2, 5_000, false, false);
Check(schedule.ReadyPlayback(ClientActivity.Closed, 6_999) is null &&
    schedule.ReadyPlayback(ClientActivity.Closed, 7_000) == 2, "a deferred read stays queued for a later attempt");
schedule.FinishPlayback(2, 7_000, true, false);
Check(!schedule.HasPlaybackRequest, "successful read clears the matching playback request");

var database = Path.GetTempFileName();
var unlinkedEpisode = new RecentItem("Pending show", null, 1, 2, 45);
var unlinkedMovie = new RecentItem("Pending film", 2026, null, null, 90);
try
{
    using (var store = new LocalStore(database))
    {
        store.Set(ScanSchedule.IntervalKey, "45");
        var matches = new PendingMatches(store);
        matches.Observe([unlinkedEpisode, unlinkedMovie], [unlinkedEpisode, unlinkedMovie]);
        var newMatches = matches.Read().Where(match => !match.Notified).ToArray();
        Check(newMatches.Length == 2, "a single round can collect multiple new notification targets");
        matches.MarkNotified(newMatches);
        matches.Observe([unlinkedEpisode], [unlinkedEpisode with { Progress = 53 }]);
        Check(matches.Read().All(match => match.Notified) &&
            matches.Read().Single(match => match.Item.IsEpisode).Item.Progress == 53, "progress updates preserve notice deduplication");
        store.SetAccount("one");
        store.SaveRound([new(three, 42)], [], now);
        Check(store.Queue().Count == 0 && store.ReadDrafts().Count == 0, "baseline has no writes or prompts");
        var deferred = new ObservedRound(now.AddMinutes(5), [new("Show", null, 2, 1, 18)]);
        store.SetJson("unprocessed", new[] { new ObservedRound(now, []), deferred });
        store.SaveRound([new(six, 18)], jump, now, [deferred]);
        Check(store.GetJson<ObservedRound[]>("unprocessed") is [{ At: var observed }] && observed == deferred.At,
            "a successful round removes only the processed offline observation");
        store.SaveRound([new(six, 18)], jump, now.AddMinutes(5));
        Check(store.Queue().Count == 4, "outbox is idempotent for repeated scans");
        Check(store.ReadDrafts().Count == 4 && store.ReadDrafts().Count(item => item.Media.Kind == Kind.Season) == 1,
            "three independent episode prompts and one season prompt");
        store.SetAccount("two");
        Check(store.Queue().Count == 0, "account switch isolates the outbox");
        store.SetAccount("one");
        Check(store.Queue().Count == 4 && store.ReadDrafts().Count == 4, "returning to previous account restores pending drafts");
    }

    using var resumed = new LocalStore(database);
    Check(ScanSchedule.TryMinutes(resumed.Get(ScanSchedule.IntervalKey), out int restoredInterval) && restoredInterval == 45,
        "custom scan interval survives reopening the settings database");
    var restoredMatches = new PendingMatches(resumed);
    Check(restoredMatches.Read().Length == 2 && restoredMatches.Read().All(match => match.Notified),
        "pending items and notification state survive application restart and a temporarily absent card");
    restoredMatches.Observe([unlinkedEpisode], []);
    Check(restoredMatches.Read() is [{ Item: var remaining }] && remaining == unlinkedMovie,
        "a successful match removes only the confirmed item");
    Check(resumed.Queue().Count == 4, "outbox persisted across restart");
    Check(resumed.GetJson<ObservedRound[]>("unprocessed")?.Length == 1, "unprocessed offline observation survived restart");
    var episodeDraft = resumed.FindDraft(three.Key)! with { Stars = 9 };
    var seasonDraft = resumed.FindDraft(season.Key)! with { Stars = 7 };
    resumed.SaveRatingInput(episodeDraft, episodeDraft.Stars, "", true);
    resumed.SaveRatingInput(seasonDraft, seasonDraft.Stars, "", true);
    resumed.Set("client_id", "test-client");
    resumed.SetSecret("oauth", JsonSerializer.Serialize(new TraktToken("test-token", "refresh", now.AddYears(20))));
    using var mock = new MockTrakt();
    using var http = new HttpClient(mock);
    var client = new TraktClient(resumed, http);
    Check(await client.EpisodeAudienceAsync(three, CancellationToken.None) is
        { Score.Value: 8.42786m, ImdbId: "tt24018662" }, "episode audience details supply the IMDb ID for older drafts");
    Check(await client.EpisodeAudienceAsync(four, CancellationToken.None) is { Score: { Value: null } } &&
        await client.SeasonAudienceAsync(season, CancellationToken.None) is { Value: 8.2202m } &&
        await client.ShowImdbAsync(100, CancellationToken.None) == "tt10638036", "Trakt distinguishes an unrated episode and a rated season");
    bool mismatchedEpisode = false;
    try { await client.EpisodeAudienceAsync(three with { Id = 90 }, CancellationToken.None); }
    catch (InvalidDataException) { mismatchedEpisode = true; }
    Check(mismatchedEpisode, "a Trakt rating from another episode cannot enter the header");
    var playback = await client.PlaybackAsync(default);
    Check(playback.Count == 2 && playback["Episode:4"] is { Tmdb: 124834, Media.Season: 1, Media.Episode: 4 }
        && playback["Movie:11"].Tmdb == 55, "movie TMDB and show TMDB identify pauses, independent of episode TMDB");
    foreach (var job in resumed.Queue())
    {
        await client.DeliverAsync(job, CancellationToken.None);
        resumed.Sent(job);
    }
    Check(resumed.Queue().Count == 0, "successful jobs leave the outbox");
    Check(resumed.FindDraft(three.Key)!.TraktDone && resumed.FindDraft(season.Key)!.TraktDone, "rating status persisted");
    var ratings = mock.Requests.Where(r => r.Path == "/sync/ratings").ToArray();
    Check(ratings.Length == 2 && HasRating(ratings[0].Body, "episodes", three.Id, 9) &&
        HasRating(ratings[1].Body, "seasons", season.Id, 7), "ratings target exact episode and season IDs");
    Check(mock.Requests.Count(r => r.Method == "POST" && r.Path == "/sync/history") == 2,
        "already-watched episode was skipped after history check");
    var pause = mock.Requests.Single(r => r.Path == "/scrobble/pause");
    Check(JsonDocument.Parse(pause.Body).RootElement.GetProperty("progress").GetDouble() == 18, "resume uses real percentage");

    resumed.SetAccount("consecutive");
    void ObserveEpisode(Media episode, double progress, int minute)
    {
        ListedItem[] current = [new(episode, progress)];
        var previous = resumed.GetJson<List<ListedItem>>("baseline");
        var at = now.AddMinutes(minute);
        var delta = previous is null ? [] : SyncRules.Compare(previous, current, catalogs, at);
        resumed.SaveRound(SyncRules.NextBaseline(previous, current), delta, at);
    }
    ObserveEpisode(three, 42, 0);
    ObserveEpisode(four, 0, 1);
    ObserveEpisode(four, 0, 2);
    Check(resumed.Queue().Count == 0 && resumed.ReadDrafts().Count == 0,
        "a next-up card at zero can persist across scans without completing an episode");
    ObserveEpisode(four, 18, 20);
    Check(resumed.FindDraft(three.Key) is { State: "new" }, "progress after a zero snapshot still completes the previous episode");
    ObserveEpisode(five, 38, 40);
    ObserveEpisode(five, 38, 41);
    var sequentialJobs = resumed.Queue();
    Check(sequentialJobs.Where(j => j.Action == "watch" && j.Inferred).Select(j => j.Media.Id).Order().SequenceEqual([3, 4]) &&
        sequentialJobs.Single(j => j.Action == "pause") is { Media.Id: 5, Value: 38 } && sequentialJobs.Count == 3,
        "checking between each episode retains both completions and only the current resume in the offline queue");
    Check(resumed.ReadDrafts().Where(d => d.State == "new" && d.Stars is null).Select(d => d.Media.Id).Order().SequenceEqual([3, 4]),
        "consecutive episodes each get one pending invitation");
    foreach (var job in sequentialJobs)
    {
        await client.DeliverAsync(job, CancellationToken.None);
        resumed.Sent(job);
    }
    ObserveEpisode(five, 38, 42);
    Check(resumed.Queue().Count == 0 && resumed.ReadDrafts().Count == 2, "a repeat scan after sending does not recreate jobs or ratings");
    ObserveEpisode(six, 12, 65);
    Check(resumed.Queue().Count == 2 && resumed.FindDraft(five.Key) is { State: "new" } &&
        resumed.FindDraft(season.Key) is { State: "new" } && resumed.FindDraft(six.Key) is null,
        "advancing one episode across seasons invites ratings for the finale and its season");
    resumed.SetAccount("one");

    resumed.SetSecret("oauth", JsonSerializer.Serialize(new TraktToken("expired", "refresh", DateTimeOffset.UtcNow.AddMinutes(-1))));
    Check(await client.CheckAccountAsync(CancellationToken.None) == "one",
        "the account can be checked after a User-Agent-authenticated token refresh");
    Check(JsonSerializer.Deserialize<TraktToken>(resumed.GetSecret("oauth")!)?.Refresh == "rotated",
        "the refreshed credentials are persisted");
    mock.RejectRefresh = true;
    resumed.SetSecret("oauth", JsonSerializer.Serialize(new TraktToken("expired", "refresh", DateTimeOffset.UtcNow.AddMinutes(-1))));
    bool needsAuthorization;
    try
    {
        await client.CheckAccountAsync(CancellationToken.None);
        needsAuthorization = false;
    }
    catch (HttpRequestException error)
    {
        needsAuthorization = error.StatusCode == HttpStatusCode.Unauthorized;
    }
    Check(needsAuthorization, "a rejected refresh is actionable as authorization rather than a network outage");

    const string subject = "https://movie.douban.com/subject/10001/";
    var filmDraft = new Draft(movie, DoubanUrl: subject);
    resumed.SaveDraft(filmDraft);
    filmDraft = resumed.SaveRatingInput(filmDraft, 9, "短评", true);
    Check(resumed.Queue().Count == 0, "movie does not enqueue an unrelated Trakt rating");
    resumed.ConfirmWebRating(filmDraft, RatingSite.Douban, subject, "one", 4);
    Check(resumed.FindDraft(movie.Key) is { ImdbDone: false, DoubanDone: true }, "partial success retains the pending destination");
    var imdbTarget = RatingSites.ImdbTitle(movie.Imdb)!;
    resumed.ConfirmWebRating(filmDraft, RatingSite.Imdb, imdbTarget, "two", 6);
    resumed.ConfirmWebRating(filmDraft, RatingSite.Imdb, RatingSites.ImdbTitle("tt7654321")!, "one", 6);
    Check(!resumed.FindDraft(movie.Key)!.ImdbDone, "a late receipt from another account or title is ignored");
    resumed.ConfirmWebRating(filmDraft, RatingSite.Imdb, imdbTarget, "one", 7);
    var edited = resumed.SaveRatingInput(filmDraft, 10, "短评", false);
    Check(edited is { ImdbDone: true, ImdbStars: 7, DoubanDone: true, DoubanStars: 4 },
        "the recorded scores are independent of the shared picker");
    resumed.ConfirmWebRating(filmDraft, RatingSite.Imdb, imdbTarget, "one", 9);
    edited = resumed.SaveRatingInput(edited, 6, "补充短评", true);
    Check(edited.FullyPublished() && edited.ImdbStars == 7 && edited.DoubanStars == 4,
        "a delayed response, a new score and an edited comment never reopen rated sites");
    var changed = resumed.SaveRatingInput(episodeDraft, 8, "text never sent", true);
    Check(changed.TraktDone && changed.TraktStars == 9 && resumed.Queue().Count == 0,
        "a confirmed Trakt rating survives edits without a new write");
    var unrated = new Draft(episodeDraft.Media with { Id = 999 });
    resumed.SaveDraft(unrated);
    resumed.SaveRatingInput(unrated, 8, "text never sent", true);
    resumed.SaveRatingInput(unrated, 8, "", true);
    Check(resumed.Queue().Count == 1 && resumed.FindDraft(unrated.Media.Key)!.Comment == "", "one pending Trakt score with no episode comment");
    resumed.SaveRatingInput(unrated, 6, "", false);
    Check(resumed.Queue().Count == 0, "saving a changed draft withdraws an obsolete queued rating");
}
finally
{
    foreach (var suffix in new[] { "", "-wal", "-shm" })
        if (File.Exists(database + suffix)) File.Delete(database + suffix);
}
await TraktHttpChecks.RunAsync(Check);
await MatchChecks.RunAsync(Check);
await ResumeChecks.RunAsync(Check);
await RatingSyncChecks.RunAsync(Check);
await ManualBatchChecks.RunAsync(Check);
await EpisodeBackfillChecks.RunAsync(Check);
await AudienceCacheChecks.RunAsync(Check);
ImdbVerificationChecks.Run(Check);
await McpRatingChecks.RunAsync(Check);
await ImdbEdgeLoginChecks.RunAsync(Check);
await AgentChecks.RunAsync(Check);
await WatchChecks.RunAsync(Check);
await RatingWindowChecks.RunAsync(Check);
Console.WriteLine($"{checks} BmhTrakt checks passed.");

Media Episode(int id, int series, int number) => new(Kind.Episode, id, "Show", ShowId: 100, Season: series,
    Episode: number, SeasonId: 200 + series, Aired: now.AddDays(-2));
IReadOnlyList<Change> Compare(Media media, double progress) => SyncRules.Compare([new(media, 20)],
    [new(media, progress)], catalogs, now);
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    checks++;
}
static bool HasRating(string json, string kind, int id, int stars)
{
    using var document = JsonDocument.Parse(json);
    var value = document.RootElement.GetProperty(kind)[0];
    return value.GetProperty("ids").GetProperty("trakt").GetInt32() == id &&
        value.GetProperty("rating").GetInt32() == stars;
}

internal sealed class MockTrakt : HttpMessageHandler
{
    public List<(string Method, string Path, string Body)> Requests { get; } = new();
    public bool RejectRefresh { get; set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        if (request.Headers.UserAgent.ToString() != "BmhTrakt/1.0")
            return new(HttpStatusCode.Forbidden);
        if (request.RequestUri.Host == "auth.trakt.tv" && path == "/oauth/token" && request.Method == HttpMethod.Post)
        {
            if (RejectRefresh) return new(HttpStatusCode.BadRequest);
            const string refresh = "{\"access_token\":\"test-token\",\"refresh_token\":\"rotated\",\"expires_in\":3600}";
            return new(HttpStatusCode.OK) { Content = new StringContent(refresh, Encoding.UTF8, "application/json") };
        }
        if (path.StartsWith("/shows/", StringComparison.Ordinal))
        {
            if (request.Method != HttpMethod.Get || request.Headers.Authorization is not null ||
                request.Headers.GetValues("trakt-api-key").Single() != "test-client")
                throw new InvalidOperationException("incorrect audience lookup authorization");
            var query = request.RequestUri.Query;
            string audience = (path, query) switch
            {
                ("/shows/100/seasons/1/episodes/3", "?extended=full") =>
                    """{"season":1,"number":3,"ids":{"trakt":3,"imdb":"tt24018662"},"rating":8.42786,"votes":395}""",
                ("/shows/100/seasons/1/episodes/4", "?extended=full") =>
                    """{"season":1,"number":4,"ids":{"trakt":4},"rating":0,"votes":0}""",
                ("/shows/100/seasons/1/info", "?extended=full") =>
                    """{"number":1,"ids":{"trakt":201},"rating":8.2202,"votes":754}""",
                ("/shows/100", "") => """{"ids":{"trakt":100,"imdb":"tt10638036"}}""",
                _ => throw new InvalidOperationException(path + query)
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(audience, Encoding.UTF8, "application/json") };
        }
        if (request.Headers.Authorization?.Parameter != "test-token") throw new InvalidOperationException("incorrect authorization");
        Requests.Add((request.Method.Method, path, body));
        var result = path switch
        {
            "/sync/history/episodes/3" => "[{}]",
            var item when item.StartsWith("/sync/history/", StringComparison.Ordinal) => "[]",
            "/sync/history" => "{\"added\":{\"episodes\":1}}",
            "/sync/ratings" => "{\"added\":{\"episodes\":1,\"seasons\":1}}",
            "/sync/ratings/episodes" or "/sync/ratings/seasons" => "[]",
            "/scrobble/pause" => "{\"action\":\"pause\"}",
            "/sync/playback/movies" => """[{"type":"movie","movie":{"title":"Film","ids":{"trakt":11,"tmdb":55}},"progress":42}]""",
            "/sync/playback/episodes" => """[{"type":"episode","show":{"title":"Show","ids":{"trakt":100,"tmdb":124834}},"episode":{"season":1,"number":4,"ids":{"trakt":4,"tmdb":999}},"progress":55}]""",
            "/users/settings" => "{\"user\":{\"ids\":{\"slug\":\"one\"}}}",
            _ => throw new InvalidOperationException(path)
        };
        return new(HttpStatusCode.OK) { Content = new StringContent(result, Encoding.UTF8, "application/json") };
    }
}
