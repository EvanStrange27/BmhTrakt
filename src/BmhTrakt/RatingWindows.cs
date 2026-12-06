using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace BmhTrakt;

internal sealed partial class TrayApp
{
    private readonly Dictionary<string, Window> ratingWindows = new();

    private void ShowInbox()
    {
        var window = CreateInboxWindow(store, OpenRating);
        window.Show();
        window.Activate();
    }

    internal static Window CreateInboxWindow(LocalStore store, Action<Draft> openRating)
    {
        var ui = new Ui();
        var body = ui.Body();
        body.Children.Add(ui.Label("待评分", 27));
        var cards = new StackPanel();
        body.Children.Add(cards);
        var window = ui.Window("爆米花同步 · 待评分", 570, 740, body);
        bool closed = false;
        int refreshQueued = 0;

        static bool Pending(Draft draft) => draft.State != "skipped" && !draft.FullyPublished();
        void Refresh()
        {
            cards.Children.Clear();
            foreach (var draft in store.ReadDrafts().Where(Pending).Reverse())
            {
                var card = new StackPanel();
                card.Children.Add(ui.Label(draft.Media.Label, 17));
                var status = string.Join(" · ", RatingSites.For(draft.Media.Kind).Select(s => s.Name() + " " +
                    (draft.Published(s) ? "已提交" : s == RatingSite.Imdb ? draft.ImdbCheck?.Label ?? "待提交" : "待提交")));
                card.Children.Add(ui.Label(draft.Stars is int stars ? $"{stars}/10 · {status}" : "尚未评分", muted: true));
                card.Children.Add(ui.Button("打开评分", (_, _) =>
                {
                    if (store.FindDraft(draft.Media.Key) is { } latest && Pending(latest)) openRating(latest);
                }));
                cards.Children.Add(ui.Card(card));
            }
            if (cards.Children.Count == 0) cards.Children.Add(ui.Label("目前没有待评分条目。", muted: true));
        }

        void QueueRefresh()
        {
            if (Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
            window.Dispatcher.InvokeAsync(() =>
            {
                Interlocked.Exchange(ref refreshQueued, 0);
                if (!closed) Refresh();
            }, DispatcherPriority.DataBind);
        }
        store.RatingsChanged += QueueRefresh;
        window.Closed += (_, _) => { closed = true; store.RatingsChanged -= QueueRefresh; };
        Refresh();
        return window;
    }

    private void OpenRating(Draft original)
    {
        if (!ratingWindows.TryGetValue(original.Media.Key, out var window)) window = CreateRatingWindow(original);
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        if (!window.IsVisible) window.Show();
        window.Activate();
    }

    internal Window CreateRatingWindow(Draft original)
    {
        var key = original.Media.Key;
        var draft = store.FindDraft(key) ?? original;
        var account = store.CurrentAccount;
        var media = draft.Media;
        var targets = RatingSites.For(media.Kind);
        var ui = new Ui();
        var body = ui.Body();
        var heading = media.Kind switch { Kind.Movie => "电影评分", Kind.Season => "整季评分", _ => "单集评分" };
        var headingText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        headingText.Children.Add(ui.Label(heading, muted: true));
        headingText.Children.Add(ui.Label(media.Label, 24));
        var header = new Grid();
        header.ColumnDefinitions.Add(new());
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.Children.Add(headingText);
        var audience = media.Kind == Kind.Movie ? null : new AudienceRatingPanel(ui, media.Kind);
        if (audience is not null)
        {
            Grid.SetColumn(audience, 1);
            header.Children.Add(audience);
        }
        body.Children.Add(header);
        var form = new StackPanel();
        var stars = new WrapPanel { Margin = new Thickness(0, 7, 0, 8) };
        var scoreRow = new DockPanel();
        var scoreLabel = ui.Label("", 18);
        scoreLabel.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(scoreLabel, Dock.Right);
        scoreRow.Children.Add(scoreLabel);
        scoreRow.Children.Add(ui.Label("你的评分", 18));
        form.Children.Add(scoreRow);
        form.Children.Add(stars);
        var comment = media.Kind == Kind.Episode ? null : ui.Input(draft.Comment, multi: true);
        if (comment is not null)
        {
            form.Children.Add(ui.Label("豆瓣短评（可选）"));
            form.Children.Add(comment);
        }
        body.Children.Add(ui.Card(form));
        var destinations = new StackPanel();
        var labels = new Dictionary<RatingSite, TextBlock>();
        var messages = new Dictionary<RatingSite, string>();
        foreach (var target in targets)
        {
            var row = new DockPanel();
            var brand = ui.ServiceHeading(target.Name());
            brand.MinWidth = 105;
            DockPanel.SetDock(brand, Dock.Left);
            row.Children.Add(brand);
            var label = ui.Label("", muted: true);
            label.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(label);
            labels.Add(target, label);
            destinations.Children.Add(row);
        }
        body.Children.Add(ui.Card(destinations));
        var summary = ui.Label("", muted: true);
        body.Children.Add(summary);
        var window = ui.Window($"爆米花同步 · {heading}", 622, 710, body);
        bool busy = false;
        bool matchingDouban = false;
        int? selection = draft.Stars;
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(exit.Token);
        var windowStop = lifetime.Token;
        Task<EpisodeAudience>? episodeDetails = null;
        var buttons = ui.Row();
        var submit = ui.Button("提交评分", primary: true);
        buttons.Children.Add(submit);
        var save = ui.Button("保存草稿", (_, _) =>
        {
            if (store.CurrentAccount == account) store.SaveRatingInput(draft, selection, comment?.Text ?? "", false);
            window.Close();
        });
        buttons.Children.Add(save);
        body.Children.Add(buttons);

        submit.Click += async (_, _) => await SubmitAsync();
        ratingWindows.Add(key, window);
        bool closed = false;
        void OnRatingChanged() => window.Dispatcher.InvokeAsync(() => { if (!closed) Refresh(); }, DispatcherPriority.DataBind);
        store.RatingsChanged += OnRatingChanged;
        window.Closed += (_, _) =>
        {
            closed = true;
            store.RatingsChanged -= OnRatingChanged;
            lifetime.Cancel();
            lifetime.Dispose();
            ratingWindows.Remove(key);
        };
        Task<EpisodeAudience> EpisodeDetails() => episodeDetails ??= trakt.EpisodeAudienceAsync(media, windowStop);

        async Task<AudienceScore?> ReadAudienceAsync(RatingSite site)
        {
            if (site == RatingSite.Trakt)
                return media.Kind == Kind.Episode ? (await EpisodeDetails()).Score : await trakt.SeasonAudienceAsync(media, windowStop);
            bool seriesPage = media.Kind == Kind.Season && site == RatingSite.Imdb;
            string? target;
            if (site == RatingSite.Douban)
                target = DoubanTarget();
            else if (seriesPage)
            {
                if (media.ShowId is not > 0 || media.Season is not int season) return null;
                var showId = await trakt.ShowImdbAsync(media.ShowId.Value, windowStop);
                target = RatingSites.ImdbTitle(showId) is string show ?
                    show + "episodes/?season=" + season.ToString(CultureInfo.InvariantCulture) : null;
            }
            else
                target = RatingSites.ImdbTitle(store.Get("imdb:" + key)) ?? RatingSites.ImdbTitle(media.Imdb) ??
                    RatingSites.ImdbTitle((await EpisodeDetails()).ImdbId);

            if (target is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(windowStop);
            timeout.CancelAfter(TimeSpan.FromSeconds(seriesPage ? 120 : 35));
            var stop = timeout.Token;
            stop.ThrowIfCancellationRequested();
            using var browser = new AudienceBrowser(site);
            await browser.StartAsync(stop);
            return await browser.ReadAsync(target, seriesPage, stop);
        }

        string? DoubanTarget() => RatingSite.Douban.Subject(store.FindDraft(key)?.DoubanUrl ?? draft.DoubanUrl);
        Task LoadAudienceAsync(RatingSite site) => audience?.LoadAsync(site, () => ReadAudienceAsync(site), windowStop)
            ?? Task.CompletedTask;

        async Task MatchDoubanAsync()
        {
            if (busy || matchingDouban || store.CurrentAccount != account || windowStop.IsCancellationRequested) return;
            matchingDouban = true;
            summary.Text = "";
            Refresh();
            try
            {
                var gate = McpGate(RatingSite.Douban);
                await gate.WaitAsync(windowStop);
                try
                {
                    await using var process = await McpProcess.OpenAsync(RatingSite.Douban, windowStop);
                    var ratings = new McpRatings(RatingSite.Douban, process.Client);
                    if (windowStop.IsCancellationRequested || store.CurrentAccount != account) return;
                    var target = RatingMatchWindow.Choose(window, RatingSite.Douban, media, ratings, windowStop);
                    if (target is null || windowStop.IsCancellationRequested || store.CurrentAccount != account ||
                        store.FindDraft(key) is not { } latest) return;
                    store.SaveDraft(latest with { DoubanUrl = target });
                    _ = LoadAudienceAsync(RatingSite.Douban);
                }
                finally { gate.Release(); }
            }
            catch (OperationCanceledException) when (windowStop.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!windowStop.IsCancellationRequested) summary.Text = error.Message;
            }
            finally
            {
                matchingDouban = false;
                if (!windowStop.IsCancellationRequested) Refresh();
            }
        }

        if (audience is not null)
        {
            bool started = false;
            if (media.Kind == Kind.Season && DoubanTarget() is null)
                audience.ShowDoubanMatch(() => _ = MatchDoubanAsync());
            window.Loaded += (_, _) =>
            {
                if (started || windowStop.IsCancellationRequested) return;
                started = true;
                foreach (var site in audience.Sites)
                    if (site != RatingSite.Douban || DoubanTarget() is not null) _ = LoadAudienceAsync(site);
            };
        }

        void Refresh()
        {
            if (store.CurrentAccount != account)
            {
                form.IsEnabled = save.IsEnabled = submit.IsEnabled = false;
                audience?.EnableDoubanMatch(false);
                summary.Text = "Trakt 账号已切换，请重新打开评分。";
                return;
            }
            for (int i = 0; i < stars.Children.Count; i++)
            {
                var choice = (Button)stars.Children[i];
                choice.Content = selection > i ? "★" : "☆";
                choice.Background = selection == i + 1 ? ui.Accent : ui.Surface;
                choice.Foreground = selection == i + 1 ? Brushes.White : selection > i ? ui.Accent : ui.Muted;
            }
            scoreLabel.Text = selection is int score ? $"{score} / 10" : "";
            var current = (store.FindDraft(key) ?? draft).Edit(selection, comment?.Text ?? "");
            foreach (var site in targets)
            {
                var scale = site == RatingSite.Douban ? 5 : 10;
                var platformScore = selection is int value ? $"{site.Stars(value)}/{scale}  ·  " : "";
                var pending = site == RatingSite.Imdb ? current.ImdbCheck?.Label : null;
                labels[site].Text = platformScore + (current.Published(site) ? "已提交" : messages.GetValueOrDefault(site) ?? pending ?? "待提交");
            }
            bool allDone = current.FullyPublished();
            submit.Content = busy ? "正在提交…" : allDone ? "已提交" : targets.Any(current.Published) ? "提交剩余平台" : "提交评分";
            if (!busy && current.ImdbCheck is { } check)
            {
                submit.Content = check.CanSubmit ? check.Status == "different" ? $"将 IMDb 评分改为 {selection} 星" : "重新提交评分" :
                    targets.Any(site => site != RatingSite.Imdb && !current.Published(site)) ? "核对 IMDb 并提交其余平台" : "核对 IMDb 评分";
            }
            if (allDone) summary.Text = "评分已提交到所有目标平台。";
            submit.IsEnabled = !busy && !matchingDouban && selection.HasValue && !allDone;
            form.IsEnabled = save.IsEnabled = !busy;
            audience?.EnableDoubanMatch(!busy && !matchingDouban);
        }
        for (int i = 1; i <= 10; i++)
        {
            int picked = i;
            var choice = ui.Button("☆", (_, _) => { selection = picked; messages.Clear(); summary.Text = ""; Refresh(); });
            choice.ToolTip = $"{picked} 星";
            System.Windows.Automation.AutomationProperties.SetName(choice, $"{picked} 星");
            stars.Children.Add(choice);
        }
        if (comment is not null) comment.TextChanged += (_, _) => { messages.Remove(RatingSite.Douban); Refresh(); };

        async Task SubmitAsync()
        {
            if (busy || matchingDouban || selection is not int score) return;
            if (account != store.CurrentAccount) { summary.Text = "Trakt 账号已切换，请重新打开评分。"; return; }
            if (!runner.Live)
            {
                draft = store.SaveRatingInput(draft, score, comment?.Text ?? "", false);
                summary.Text = "已保存草稿。在托盘设置中启用实际同步后即可发布。";
                return;
            }
            var stop = lifetime.Token;
            busy = true;
            messages.Clear();
            summary.Text = "";
            try
            {
                draft = store.SaveRatingInput(draft, score, comment?.Text ?? "", true);
                void CheckDraft()
                {
                    stop.ThrowIfCancellationRequested();
                    if (!runner.Live || account != store.CurrentAccount || store.FindDraft(key) is not { } current ||
                        current.State == "skipped" || current.Stars != score || current.Comment != draft.Comment)
                        throw new InvalidOperationException("评分或同步设置已变更，请重新提交");
                }
                async Task PublishMcpAsync()
                {
                    foreach (var site in targets.Where(site => site != RatingSite.Trakt && !draft.Published(site)))
                    {
                        try
                        {
                            CheckDraft();
                            var attempt = store.FindDraft(key)!;
                            if (site == RatingSite.Imdb && attempt.ImdbCheck is { CanSubmit: false })
                            {
                                messages[site] = "正在核对已有 IMDb 评分…";
                                Refresh();
                                await VerifyImdbDraftAsync(attempt, account, window, stop);
                                messages.Remove(site);
                                continue;
                            }
                            var gate = McpGate(site);
                            await gate.WaitAsync(stop);
                            try
                            {
                                CheckDraft();
                                attempt = store.FindDraft(key)!;
                                if (attempt.Published(site)) continue;
                                var viewer = site == RatingSite.Imdb ? McpProcess.ImdbViewer() : null;
                                messages[site] = "正在核对条目和评分…";
                                Refresh();
                                await using var process = await McpProcess.OpenAsync(site, stop);
                                var ratings = new McpRatings(site, process.Client);
                                var known = site == RatingSite.Imdb
                                    ? RatingSites.ImdbTitle(store.Get("imdb:" + key) ?? media.Imdb)
                                    : site.Subject(attempt.DoubanUrl);
                                bool imdbWriteStarted = false;
                                void Guard()
                                {
                                    CheckDraft();
                                    if (site == RatingSite.Imdb && viewer != McpProcess.ImdbViewer())
                                        throw new InvalidOperationException("IMDb 登录已变化，请重新提交。");
                                }
                                async Task PublishTargetAsync(string target)
                                {
                                    await ratings.PublishAsync(target, media.Kind, site.Stars(score), draft.Comment, Guard, () =>
                                    {
                                        if (viewer is null) throw new InvalidOperationException("请先在设置中登录 IMDb。");
                                        var check = new ImdbCheck(target, viewer, DateTimeOffset.UtcNow.AddSeconds(8), Guid.NewGuid());
                                        if (!store.UpdateImdbCheck(attempt, target, account, check))
                                            throw new InvalidOperationException("评分或条目已变更，请重新打开。");
                                        attempt = attempt with { ImdbCheck = check };
                                        imdbWriteStarted = true;
                                    }, stop);
                                    Guard();
                                    store.ConfirmWebRating(attempt, site, target, account);
                                }

                                if (known is not null)
                                {
                                    try { await PublishTargetAsync(known); }
                                    catch (RatingTargetException) when (site == RatingSite.Imdb && !imdbWriteStarted) { known = null; }
                                }
                                if (known is null)
                                {
                                    var target = RatingMatchWindow.Choose(window, site, media, ratings, stop)
                                        ?? throw new RatingMatchPendingException();
                                    Guard();
                                    if (site == RatingSite.Imdb) store.Set("imdb:" + key, new Uri(target).Segments[^1].Trim('/'));
                                    else store.SaveDraft(store.FindDraft(key)! with { DoubanUrl = target });
                                    _ = LoadAudienceAsync(site);
                                    await PublishTargetAsync(target);
                                }
                                messages.Remove(site);
                                SaveService(site.Name(), new("MCP 已连接", $"{site.Name()} 已登录", DateTimeOffset.Now));
                            }
                            finally { gate.Release(); }
                        }
                        catch (Exception error) when (!stop.IsCancellationRequested)
                        {
                            messages[site] = error is TimeoutException ? $"{site.Name()} MCP 请求超时，可重新核对" : error.Message;
                            if (error is RatingMatchPendingException && store.CurrentAccount == account)
                                NotifyRatingMatch(site, media, account);
                        }
                        if (!stop.IsCancellationRequested) Refresh();
                    }
                }
                async Task PublishTraktAsync()
                {
                    if (!targets.Contains(RatingSite.Trakt) || draft.TraktDone) return;
                    messages[RatingSite.Trakt] = "正在提交…";
                    Refresh();
                    var delivery = await runner.SendPendingAsync(stop, acquire: true);
                    if (delivery.Health == SyncHealth.AuthorizationRequired) ObserveIncident("trakt", delivery.Health);
                    messages[RatingSite.Trakt] = delivery.Message ?? "等待 Trakt 确认";
                }
                await Task.WhenAll(PublishTraktAsync(), PublishMcpAsync());
                var latest = store.FindDraft(key) ?? draft;
                summary.Text = latest.FullyPublished() ? "评分已提交到所有目标平台。" :
                    latest.ImdbCheck is { CanSubmit: false, HasMcpSession: true } ? "可以关闭窗口，IMDb 评分会在后台继续核对。" : "草稿已保存，可重试尚未完成的平台。";
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error) { summary.Text = error.Message; }
            finally { busy = false; if (!stop.IsCancellationRequested) Refresh(); }
        }

        Refresh();
        return window;
    }
}
