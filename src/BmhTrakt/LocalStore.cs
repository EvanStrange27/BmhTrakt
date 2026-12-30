using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;

namespace BmhTrakt;

internal sealed class LocalStore : IDisposable
{
    private readonly SqliteConnection db;
    private readonly object gate = new();
    public event Action? RatingsChanged;
    public static string AppData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BmhTrakt");

    public LocalStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        db = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var schema = db.CreateCommand();
        schema.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT);
            CREATE TABLE IF NOT EXISTS outbox (key TEXT PRIMARY KEY, payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS drafts (key TEXT PRIMARY KEY, payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS finishes (key TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS audience_scores (
                site INTEGER NOT NULL, target TEXT NOT NULL, payload TEXT NOT NULL, fetched_at INTEGER NOT NULL,
                PRIMARY KEY (site, target)
            );
            CREATE TABLE IF NOT EXISTS audience_imdb_ids (
                key TEXT PRIMARY KEY, value TEXT NOT NULL, saved_at INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS account_archive (
                account TEXT NOT NULL, source TEXT NOT NULL, key TEXT NOT NULL, payload TEXT,
                PRIMARY KEY (account, source, key)
            );
            """;
        schema.ExecuteNonQuery();
        MigrateImdbChecks();
    }

    private SqliteCommand Command(string sql, SqliteTransaction? tx, params (string Name, object Value)[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private int Write(string sql, SqliteTransaction? tx, params (string Name, object Value)[] values)
    {
        using var cmd = Command(sql, tx, values);
        return cmd.ExecuteNonQuery();
    }

    private string? Scalar(string sql, string key, SqliteTransaction? tx = null)
    {
        using var cmd = Command(sql, tx, ("$key", key));
        return cmd.ExecuteScalar() as string;
    }

    public string? Get(string key)
    {
        lock (gate) return Scalar("SELECT value FROM settings WHERE key = $key", key);
    }

    public void Set(string key, string? value)
    {
        lock (gate)
        {
            if (value is null) Write("DELETE FROM settings WHERE key = $key", null, ("$key", key));
            else SetSetting(key, value, null);
        }
    }

    private void SetSetting(string key, string value, SqliteTransaction? tx) => Write(
        "INSERT INTO settings VALUES ($key,$p) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
        tx, ("$key", key), ("$p", value));

    public void SetSecret(string key, string value)
    {
        Set(key, Protect(value));
    }

    private static string Protect(string value) => Convert.ToBase64String(
        ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));

    public string? GetSecret(string key)
    {
        var encoded = Get(key);
        return encoded is null ? null : Encoding.UTF8.GetString(ProtectedData.Unprotect(
            Convert.FromBase64String(encoded), null, DataProtectionScope.CurrentUser));
    }

    public T? GetJson<T>(string key) => Get(key) is string value ? JsonSerializer.Deserialize<T>(value) : default;

    public void SetJson<T>(string key, T value) => Set(key, JsonSerializer.Serialize(value));

    // A receipt and the removal of its approval must survive a crash together.
    public void SaveWatchProgress(string snapshotKey, WatchSnapshot snapshot, string journalKey, WatchJournal journal)
    {
        var data = JsonSerializer.Serialize(snapshot);
        var log = JsonSerializer.Serialize(journal);
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            SetSetting(snapshotKey, data, tx);
            SetSetting(journalKey, log, tx);
            tx.Commit();
        }
    }

    public CachedAudienceScore? GetAudienceScore(AudienceTarget target)
    {
        lock (gate)
        {
            using var query = Command("SELECT payload, fetched_at FROM audience_scores WHERE site=$site AND target=$target",
                null, ("$site", (int)target.Site), ("$target", target.Url));
            using var row = query.ExecuteReader();
            if (!row.Read() || JsonSerializer.Deserialize<AudienceScore>(row.GetString(0)) is not { } score) return null;
            return new(score, DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(1)));
        }
    }

    public void SaveAudienceScore(AudienceTarget target, AudienceScore score, DateTimeOffset now)
    {
        lock (gate)
            Write("""
                INSERT INTO audience_scores VALUES ($site,$target,$score,$at)
                ON CONFLICT (site,target) DO UPDATE SET payload=excluded.payload,fetched_at=excluded.fetched_at
                WHERE excluded.fetched_at >= audience_scores.fetched_at
                """, null, ("$site", (int)target.Site), ("$target", target.Url),
                ("$score", JsonSerializer.Serialize(score)), ("$at", now.ToUnixTimeMilliseconds()));
    }

    public string? GetAudienceImdbId(string key)
    {
        lock (gate) return Scalar("SELECT value FROM audience_imdb_ids WHERE key=$key", key);
    }

    public void SaveAudienceImdbId(string key, string id, DateTimeOffset now)
    {
        lock (gate)
            Write("""
                INSERT INTO audience_imdb_ids VALUES ($key,$id,$at)
                ON CONFLICT (key) DO UPDATE SET value=excluded.value,saved_at=excluded.saved_at
                """, null, ("$key", key), ("$id", id), ("$at", now.ToUnixTimeMilliseconds()));
    }

    public void PruneAudienceScores(DateTimeOffset cutoff)
    {
        lock (gate)
            Write("DELETE FROM audience_scores WHERE fetched_at <= $at; DELETE FROM audience_imdb_ids WHERE saved_at <= $at",
                null, ("$at", cutoff.ToUnixTimeMilliseconds()));
    }

    public string? CurrentAccount => Get("account");

    public bool HasWatchSnapshots()
    {
        lock (gate) return Scalar("SELECT key FROM settings WHERE key GLOB $key LIMIT 1", "watch:*:snapshot") is not null;
    }

    public void SetAccount(string account, string? authorization = null)
    {
        bool switched = false;
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            var previous = Scalar("SELECT value FROM settings WHERE key = $key", "account", tx);
            if (previous is not null && previous != account)
            {
                switched = true;
                Write("""
                    INSERT OR REPLACE INTO account_archive SELECT $old,'outbox',key,payload FROM outbox;
                    INSERT OR REPLACE INTO account_archive SELECT $old,'drafts',key,payload FROM drafts;
                    INSERT OR REPLACE INTO account_archive SELECT $old,'finishes',key,NULL FROM finishes;
                    INSERT OR REPLACE INTO account_archive SELECT $old,'settings',key,value FROM settings
                        WHERE key IN ('baseline','preview_baseline','seen_shows','preview_seen_shows','unprocessed','resume_writes','last_manual_scan',
                            'cloud_watched_episodes','cloud_watched_movies','cloud_personal_ratings','rating_history');
                    DELETE FROM outbox;
                    DELETE FROM drafts;
                    DELETE FROM finishes;
                    DELETE FROM settings WHERE key IN ('baseline','preview_baseline','seen_shows','preview_seen_shows','unprocessed','resume_writes','last_manual_scan',
                        'cloud_watched_episodes','cloud_watched_movies','cloud_personal_ratings','rating_history');
                    INSERT INTO outbox SELECT key,payload FROM account_archive WHERE account=$new AND source='outbox';
                    INSERT INTO drafts SELECT key,payload FROM account_archive WHERE account=$new AND source='drafts';
                    INSERT INTO finishes SELECT key FROM account_archive WHERE account=$new AND source='finishes';
                    INSERT INTO settings SELECT key,payload FROM account_archive WHERE account=$new AND source='settings';
                    DELETE FROM account_archive WHERE account=$new;
                    """, tx, ("$old", previous), ("$new", account));
            }
            SetSetting("account", account, tx);
            if (authorization is not null) SetSetting("oauth", Protect(authorization), tx);
            tx.Commit();
        }
        if (switched) { MigrateImdbChecks(); RatingsChanged?.Invoke(); }
    }

    public IReadOnlyList<Media> SaveRound(IReadOnlyList<ListedItem>? snapshot, IReadOnlyList<Change> changes, DateTimeOffset now,
        IReadOnlyList<ObservedRound>? remaining = null, IReadOnlyDictionary<string, int>? scores = null,
        IReadOnlySet<int>? seenShows = null)
    {
        var addedDrafts = new List<Media>();
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            if (snapshot is not null) SetSetting("baseline", JsonSerializer.Serialize(snapshot), tx);
            if (seenShows is not null) SetSetting("seen_shows", JsonSerializer.Serialize(seenShows), tx);
            if (remaining is not null) SetSetting("unprocessed", JsonSerializer.Serialize(remaining), tx);
            foreach (var change in changes)
            {
                var media = change.Media;
                if (change.Watched)
                {
                    if (Write("INSERT OR IGNORE INTO finishes VALUES ($key)", tx, ("$key", media.Key)) == 0) continue;
                    Write("DELETE FROM outbox WHERE key=$key", tx, ("$key", "pause:" + media.Key));
                    Enqueue(new(media, "watch", 0, now, change.Inferred), tx);
                    if (AddDraft(RatingDraft(media, "new", scores), tx)) addedDrafts.Add(media);
                    if (SyncRules.SeasonInvitation(media) is { } season && AddDraft(RatingDraft(season, "new", scores), tx))
                        addedDrafts.Add(season);
                }
                else if (Scalar("SELECT key FROM finishes WHERE key=$key", media.Key, tx) is null)
                {
                    Enqueue(new(media, "pause", change.Progress, now), tx);
                }
            }
            tx.Commit();
        }
        if (addedDrafts.Count != 0) RatingsChanged?.Invoke();
        return addedDrafts;
    }

    // A user-confirmed archive import must not generate a burst of "just
    // watched" notifications. A later play with a newer timestamp is independent.
    public void RememberImportedWatch(string account, Media media, DateTimeOffset? when)
    {
        if (when is null || when < DateTimeOffset.UtcNow.AddDays(-8)) return;
        var time = when.Value.ToUnixTimeSeconds();
        SetJson("watch:quiet:" + account + ":" + media.Key, time);
        if (media.IsFinale && media.SeasonId is int id) SetJson($"watch:quiet:{account}:Season:{id}", time);
    }

    public int ImportRatingHistory(RatingHistory current, RatingHistory? previous,
        IEnumerable<Media> media, IReadOnlyDictionary<string, int>? scores)
    {
        int added = 0;
        lock (gate)
        {
            var account = CurrentAccount;
            using var tx = db.BeginTransaction();
            foreach (var item in media)
            {
                if (current.WatchedAt?.TryGetValue(item.Key, out var at) == true &&
                    long.TryParse(Scalar("SELECT value FROM settings WHERE key=$key",
                        "watch:quiet:" + account + ":" + item.Key, tx), out var cutoff) &&
                    at.ToUnixTimeSeconds() <= cutoff + 1) continue;
                var state = previous?.WatchedAt is { } prior && !prior.ContainsKey(item.Key) ? "new" : "pending";
                if (AddDraft(RatingDraft(item, state, scores), tx)) added++;
            }
            SetSetting("rating_history", JsonSerializer.Serialize(current), tx);
            tx.Commit();
        }
        RatingsChanged?.Invoke();
        return added;
    }

    public IReadOnlyList<Draft> ReadPendingRatings(DateTimeOffset now)
    {
        lock (gate)
        {
            var watched = GetJson<RatingHistory>("rating_history")?.WatchedAt;
            if (watched is null) return [];
            return watched.Where(entry => RatingHistory.IsRecent(entry.Value, now))
                .OrderByDescending(entry => entry.Value).Select(entry => FindDraft(entry.Key))
                .OfType<Draft>().Where(draft => draft.State != "skipped" && !draft.FullyPublished()).ToArray();
        }
    }

    public void ApplyPersonalRatings(Dictionary<Kind, PersonalRatings> ratings, IReadOnlyDictionary<string, int> scores)
    {
        bool changed = false;
        lock (gate)
        {
            var drafts = ReadDrafts();
            using var tx = db.BeginTransaction();
            foreach (var draft in drafts)
            {
                if (draft.State == "skipped" || draft.FullyPublished() ||
                    !scores.TryGetValue(draft.Media.Key, out int score)) continue;
                var updated = WithTraktScore(draft, score);
                if (updated == draft) continue;
                WriteDraft(updated, tx);
                if (updated.TraktDone)
                    Write("DELETE FROM outbox WHERE key=$key", tx, ("$key", "rating:" + draft.Media.Key));
                changed = true;
            }
            SetSetting("cloud_personal_ratings", JsonSerializer.Serialize(ratings), tx);
            tx.Commit();
        }
        if (changed) RatingsChanged?.Invoke();
    }

    private static Draft WithTraktScore(Draft draft, int score) => draft.Media.Kind == Kind.Movie
        ? draft with { Stars = draft.Stars ?? score }
        : draft with { Stars = draft.Stars ?? score, TraktDone = true, TraktStars = score };

    private static Draft RatingDraft(Media media, string state, IReadOnlyDictionary<string, int>? scores) =>
        scores is not null && scores.TryGetValue(media.Key, out int score)
            ? WithTraktScore(new(media, State: state), score)
            : new(media, State: state);

    public void ApplyWatchedEpisodes(WatchedEpisodes watched, bool historyChanged, Dictionary<string, ResumeWrite> writes)
    {
        lock (gate)
        {
            var queued = Queue();
            var baseline = GetJson<List<ListedItem>>("baseline");
            using var tx = db.BeginTransaction();
            if (historyChanged) SetSetting("cloud_watched_episodes", JsonSerializer.Serialize(watched), tx);
            bool removed = false;
            foreach (var key in writes.Keys.ToArray())
                if (key.StartsWith("Episode:", StringComparison.Ordinal) && int.TryParse(key.AsSpan(8), out var id) && watched.Ids.Contains(id))
                    removed |= writes.Remove(key);
            if (removed) SetSetting("resume_writes", JsonSerializer.Serialize(writes), tx);
            foreach (var job in queued)
                if (job.Action == "pause" && watched.Contains(job.Media))
                    Write("DELETE FROM outbox WHERE key=$key", tx, ("$key", job.Key));
            if (baseline?.Any(i => watched.Contains(i.Media) && i.Progress != 100) == true)
                SetSetting("baseline", JsonSerializer.Serialize(baseline.Select(i => watched.Contains(i.Media)
                    ? i with { Progress = 100 } : i)), tx);
            tx.Commit();
        }
    }

    // A previously interrupted seek can have saved a different position. Resolve it from
    // the new snapshot and persist the upload together with the receipt, across restarts.
    public void ResolveInterruptedResume(Dictionary<string, ResumeWrite> writes, ListedItem local, bool upload, DateTimeOffset now)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            if (upload) Enqueue(new(local.Media, "pause", local.Progress, now), tx);
            SetSetting("resume_writes", JsonSerializer.Serialize(writes), tx);
            tx.Commit();
        }
    }

    public void SaveImport(Dictionary<string, ResumeWrite> writes, IReadOnlyList<ListedItem> baseline, RecentItem card, Media media)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            // The CLI verified the library TMDB ID. Keep the localized caption resolvable on later forward scans.
            var titleId = media.Kind == Kind.Movie ? media.Id : media.ShowId;
            if (titleId.HasValue)
            {
                var title = new Media(media.Kind, titleId.Value, card.Title, media.Year,
                    Imdb: media.Kind == Kind.Movie ? media.Imdb : null);
                Write("INSERT OR IGNORE INTO settings VALUES ($key,$p)", tx,
                    ("$key", "title:" + card.TitleKey), ("$p", JsonSerializer.Serialize(title)));
                if (card.Season is null && media.Season is int season)
                    Write("INSERT OR IGNORE INTO settings VALUES ($key,$p)", tx,
                        ("$key", "season:" + card.Key), ("$p", JsonSerializer.Serialize(season)));
            }
            SetSetting("resume_writes", JsonSerializer.Serialize(writes), tx);
            SetSetting("baseline", JsonSerializer.Serialize(baseline), tx);
            tx.Commit();
        }
    }

    private bool AddDraft(Draft draft, SqliteTransaction tx) => Write(
        "INSERT OR IGNORE INTO drafts VALUES ($key,$p)", tx, ("$key", draft.Media.Key), ("$p", JsonSerializer.Serialize(draft))) != 0;

    public void SaveDraft(Draft draft)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            WriteDraft(draft, tx);
            if (draft.State == "skipped")
                Write("DELETE FROM outbox WHERE key=$key", tx, ("$key", "rating:" + draft.Media.Key));
            tx.Commit();
        }
        RatingsChanged?.Invoke();
    }

    private void WriteDraft(Draft draft, SqliteTransaction? tx = null) => Write(
        "INSERT INTO drafts VALUES ($key,$p) ON CONFLICT(key) DO UPDATE SET payload=excluded.payload",
        tx, ("$key", draft.Media.Key), ("$p", JsonSerializer.Serialize(draft)));

    public Draft? FindDraft(string key)
    {
        lock (gate)
        {
            var json = Scalar("SELECT payload FROM drafts WHERE key=$key", key);
            return json is null ? null : JsonSerializer.Deserialize<Draft>(json);
        }
    }

    public IReadOnlyList<Draft> ReadDrafts() { lock (gate) return Read<Draft>("SELECT payload FROM drafts ORDER BY rowid"); }

    private void MigrateImdbChecks()
    {
        lock (gate)
        {
            // Earlier versions saved an IMDb mapping on a submission attempt. An ordinary saved draft has no such marker.
            var old = Read<Draft>("""
                SELECT d.payload FROM drafts d JOIN settings s ON s.key='imdb:' || d.key
                WHERE json_type(d.payload,'$.ImdbCheck') IS NULL AND json_extract(d.payload,'$.ImdbDone')=0
                    AND json_extract(d.payload,'$.Stars') BETWEEN 1 AND 10 AND json_extract(d.payload,'$.State')!='skipped'
                """);
            foreach (var draft in old)
            {
                var target = RatingSites.ImdbTitle(Get("imdb:" + draft.Media.Key));
                if (target is not null && draft.Media.Kind != Kind.Season)
                    WriteDraft(draft with { ImdbCheck = new(target, null, DateTimeOffset.UtcNow, Guid.NewGuid(), Legacy: true) });
            }
        }
    }

    public string? WebRatingTarget(Draft draft, RatingSite site) => site switch
    {
        RatingSite.Imdb => RatingSites.ImdbTitle(Get("imdb:" + draft.Media.Key) ?? draft.Media.Imdb ??
            (draft.Media.Kind == Kind.Episode ? GetAudienceImdbId(draft.Media.Key) : null)),
        RatingSite.Douban => site.Subject(draft.DoubanUrl),
        _ => null
    };

    // An actual vote belongs to the account and title, independently of the editable score.
    public bool UpdateImdbCheck(Draft expected, string target, string? account, ImdbCheck? next, int? confirmedStars = null)
    {
        lock (gate)
        {
            if (CurrentAccount != account || FindDraft(expected.Media.Key) is not { } current || current.ImdbDone ||
                current.State == "skipped" || WebRatingTarget(current, RatingSite.Imdb) != target ||
                (confirmedStars.HasValue ? current.ImdbCheck?.Attempt != expected.ImdbCheck?.Attempt :
                    current.Stars is null || current.Stars != expected.Stars || current.ImdbCheck != expected.ImdbCheck))
                return false;
            WriteDraft(current with { ImdbDone = confirmedStars.HasValue, ImdbStars = confirmedStars, ImdbCheck = next });
        }
        RatingsChanged?.Invoke();
        return true;
    }

    public Draft SaveRatingInput(Draft previous, int? stars, string comment, bool submit)
    {
        Draft draft;
        lock (gate)
        {
            var current = FindDraft(previous.Media.Key) ?? throw new InvalidOperationException("评分条目已切换。");
            draft = current.Edit(stars, comment);
            using var tx = db.BeginTransaction();
            WriteDraft(draft, tx);
            string jobKey = "rating:" + draft.Media.Key;
            if (current.Stars != stars || draft.TraktDone)
                Write("DELETE FROM outbox WHERE key=$key", tx, ("$key", jobKey));
            if (submit && stars is int score && draft.Media.Kind != Kind.Movie && !draft.TraktDone &&
                Scalar("SELECT key FROM outbox WHERE key=$key", jobKey, tx) is null)
                Enqueue(new(draft.Media, "rating", score, DateTimeOffset.UtcNow), tx);
            tx.Commit();
        }
        RatingsChanged?.Invoke();
        return draft;
    }

    public void ConfirmWebRating(Draft submitted, RatingSite site, string target, string? account, int stars)
    {
        if (site == RatingSite.Imdb)
        {
            UpdateImdbCheck(submitted, target, account, null, confirmedStars: stars);
            return;
        }
        lock (gate)
        {
            if (CurrentAccount != account || FindDraft(submitted.Media.Key) is not { } latest ||
                latest.State == "skipped" || site != RatingSite.Douban || latest.DoubanDone ||
                WebRatingTarget(latest, site) != target) return;
            WriteDraft(latest with { DoubanDone = true, DoubanStars = stars });
        }
        RatingsChanged?.Invoke();
    }

    private void Enqueue(SyncJob job, SqliteTransaction tx) => Write(
        """
        INSERT INTO outbox VALUES ($key,$p) ON CONFLICT(key) DO UPDATE SET payload=excluded.payload
        WHERE json_extract(excluded.payload,'$.Action') != 'pause'
           OR json_extract(excluded.payload,'$.Value') >= json_extract(outbox.payload,'$.Value')
        """,
        tx, ("$key", job.Key), ("$p", JsonSerializer.Serialize(job)));

    public IReadOnlyList<SyncJob> Queue() { lock (gate) return Read<SyncJob>("SELECT payload FROM outbox ORDER BY rowid"); }

    public bool IsQueuedRating(SyncJob job)
    {
        lock (gate)
            return FindDraft(job.Media.Key) is { TraktDone: false, State: not "skipped" } draft &&
                draft.Stars == job.Value && Scalar("SELECT payload FROM outbox WHERE key=$key", job.Key) is string json &&
                JsonSerializer.Deserialize<SyncJob>(json) == job;
    }

    public void Sent(SyncJob job, int? recordedStars = null)
    {
        bool ratingConfirmed = false;
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            var count = Write("DELETE FROM outbox WHERE key=$key AND payload=$p", tx,
                ("$key", job.Key), ("$p", JsonSerializer.Serialize(job)));
            if (count > 0 && job.Action == "rating" &&
                Scalar("SELECT payload FROM drafts WHERE key=$key", job.Media.Key, tx) is string json &&
                JsonSerializer.Deserialize<Draft>(json) is { TraktDone: false, State: not "skipped" } draft && draft.Stars == job.Value)
            {
                WriteDraft(draft with { TraktDone = true, TraktStars = recordedStars ?? (int)job.Value }, tx);
                ratingConfirmed = true;
            }
            tx.Commit();
        }
        if (ratingConfirmed) RatingsChanged?.Invoke();
    }

    private List<T> Read<T>(string sql)
    {
        using var cmd = Command(sql, null);
        using var reader = cmd.ExecuteReader();
        var items = new List<T>();
        while (reader.Read()) items.Add(JsonSerializer.Deserialize<T>(reader.GetString(0))!);
        return items;
    }

    public void Dispose() { lock (gate) db.Dispose(); }
}
