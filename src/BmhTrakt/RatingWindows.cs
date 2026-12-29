using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace BmhTrakt;

internal sealed partial class TrayApp
{
    private readonly Dictionary<string, Window> ratingWindows = new();
    private Window? ratingInbox;

    private void ShowInbox()
    {
        if (ratingInbox is null)
        {
            ratingInbox = CreateInboxWindow(store, OpenRating, CheckPersonalAsync, exit.Token);
            ratingInbox.Closed += (_, _) => ratingInbox = null;
            ratingInbox.Show();
        }
        if (ratingInbox.WindowState == WindowState.Minimized) ratingInbox.WindowState = WindowState.Normal;
        ratingInbox.Activate();
    }

    internal static Window CreateInboxWindow(LocalStore store, Action<Draft> openRating,
        Func<Draft, RatingSite, CancellationToken, Task<string?>>? check = null, CancellationToken stop = default)
    {
        var ui = new Ui();
        var body = new Grid { Margin = new Thickness(26, 22, 26, 24) };
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new());
        var header = new StackPanel();
        var top = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        top.ColumnDefinitions.Add(new() { MinWidth = 150 });
        top.ColumnDefinitions.Add(new() { MaxWidth = 260, Width = new GridLength(1.6, GridUnitType.Star) });
        var heading = ui.Row();
        heading.Margin = new Thickness(0, 0, 18, 0);
        heading.Children.Add(ui.Label("待评分", 26));
        var count = ui.Label("", 15, muted: true);
        count.Margin = new Thickness(10, 3, 0, 0);
        count.VerticalAlignment = VerticalAlignment.Center;
        heading.Children.Add(count);
        top.Children.Add(heading);
        var search = ui.Input();
        var find = ui.Search(search, "搜索片名");
        Grid.SetColumn(find, 1);
        find.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Add(find);
        header.Children.Add(top);
        var receipts = new StackPanel();
        header.Children.Add(new ScrollViewer { Content = receipts, MaxHeight = 110,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        body.Children.Add(header);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = lifetime.Token;
        var account = store.CurrentAccount;
        var checks = new Dictionary<(RatingSite, string), Task<string?>>();
        // Only one inbox read per site may queue at the shared gate ahead of an open editor.
        var readers = Enum.GetValues<RatingSite>().ToDictionary(site => site, _ => new SemaphoreSlim(1, 1));
        async Task<string?> QueryAsync(Draft draft, RatingSite site, string? expectedAccount)
        {
            var reader = readers[site];
            await reader.WaitAsync(token);
            try
            {
                if (store.CurrentAccount != expectedAccount) return "待核对";
                return await check!(draft, site, token);
            }
            finally { reader.Release(); }
        }

        async Task<string> CheckOnce(Draft draft, RatingSite site)
        {
            // One Trakt activity check covers every card of this kind. Web lookups are per title.
            var key = site == RatingSite.Trakt ? draft.Media.Plural : draft.Media.Key + store.WebRatingTarget(draft, site);
            if (!checks.TryGetValue((site, key), out var task))
                checks[(site, key)] = task = QueryAsync(draft, site, account);
            var result = await task;
            token.ThrowIfCancellationRequested();
            var latest = store.FindDraft(draft.Media.Key);
            return latest?.Published(site) == true ? latest.RecordedLabel(site) : result ?? "未评分";
        }
        var cards = new RatingInboxList(ui, draft =>
        {
            if (store.ReadPendingRatings(DateTimeOffset.UtcNow).FirstOrDefault(item => item.Media.Key == draft.Media.Key)
                is { } latest) openRating(latest);
        }, check is null ? null : CheckOnce);
        var empty = ui.Label("", 16, muted: true);
        empty.TextAlignment = TextAlignment.Center;
        empty.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRow(cards, 1);
        Grid.SetRow(empty, 1);
        body.Children.Add(cards);
        body.Children.Add(empty);
        var window = ui.Window("爆米花同步 · 待评分", 620, 740, body, scrollable: false);
        window.MinHeight = Math.Min(window.Height, 370);
        bool closed = false;
        int refreshQueued = 0;

        void Filter()
        {
            var term = search.Text.Trim();
            cards.Items.Filter = term.Length == 0 ? null :
                item => item is Draft draft && draft.Media.Label.Contains(term, StringComparison.OrdinalIgnoreCase);
            int matches = cards.Items.Count;
            count.Text = matches.ToString();
            empty.Text = term.Length == 0 ? "目前没有待评分条目。" : "没有找到匹配的作品。";
            cards.Visibility = matches == 0 ? Visibility.Collapsed : Visibility.Visible;
            empty.Visibility = matches == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        search.TextChanged += (_, _) => Filter();
        window.KeyDown += (_, e) =>
        {
            if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control) return;
            search.Focus();
            search.SelectAll();
            e.Handled = true;
        };

        void Refresh()
        {
            var pending = store.ReadPendingRatings(DateTimeOffset.UtcNow);
            bool accountChanged = account != store.CurrentAccount;
            if (accountChanged)
            {
                account = store.CurrentAccount;
                checks.Clear();
                receipts.Children.Clear();
            }
            else if (cards.ItemsSource is IReadOnlyList<Draft> current)
            {
                if (pending.SequenceEqual(current)) return;
                var remaining = pending.Select(d => d.Media.Key).ToHashSet();
                foreach (var prior in current.Where(d => !remaining.Contains(d.Media.Key)))
                {
                    var completed = store.FindDraft(prior.Media.Key);
                    if (completed?.FullyPublished() != true) continue;
                    var receipt = ui.Label($"{completed.Media.Label} · {RatingInboxList.Status(completed)}", 13);
                    receipt.Foreground = ui.Success;
                    receipts.Children.Insert(0, receipt);
                }
            }
            cards.ItemsSource = pending;
            if (accountChanged) search.Clear();
            Filter();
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
        var expiry = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
        expiry.Tick += (_, _) => Refresh();
        window.Loaded += (_, _) => expiry.Start();
        window.Closed += (_, _) =>
        {
            closed = true;
            expiry.Stop();
            store.RatingsChanged -= QueueRefresh;
            lifetime.Cancel();
            lifetime.Dispose();
        };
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
        body.Margin = new Thickness(26, 22, 26, 0);
        var heading = media.Kind switch { Kind.Movie => "电影评分", Kind.Season => "整季评分", _ => "单集评分" };
        var header = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        header.RowDefinitions.Add(new() { Height = GridLength.Auto });
        header.RowDefinitions.Add(new());
        header.ColumnDefinitions.Add(new());
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(ui.Label(heading, 13, muted: true));
        title.Children.Add(ui.Label(media.Label, 24));
        Grid.SetRowSpan(title, 2);
        header.Children.Add(title);
        var audience = media.Kind == Kind.Movie ? null : new AudienceRatingPanel(ui, media.Kind);
        if (audience is not null)
        {
            var caption = ui.Label("观众评分", 13, muted: true);
            caption.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(caption, 1);
            header.Children.Add(caption);
            audience.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetRow(audience, 1);
            Grid.SetColumn(audience, 1);
            header.Children.Add(audience);
        }
        body.Children.Add(header);
        var form = new StackPanel();
        var stars = new UniformGrid { Rows = 1, Columns = 10, Margin = new Thickness(0, 5, 0, 6) };
        AutomationProperties.SetName(stars, "你的评分");
        var scoreRow = new DockPanel();
        var scoreLabel = ui.Label("", 18);
        scoreLabel.Foreground = ui.AccentText;
        scoreLabel.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(scoreLabel, Dock.Right);
        scoreRow.Children.Add(scoreLabel);
        scoreRow.Children.Add(ui.Label("你的评分", 18));
        form.Children.Add(scoreRow);
        form.Children.Add(stars);
        var comment = media.Kind == Kind.Episode ? null : ui.Input(draft.Comment, multi: true);
        if (comment is not null)
        {
            var prompt = ui.Label("豆瓣短评（可选）");
            prompt.Margin = new Thickness(0, 10, 0, 3);
            form.Children.Add(prompt);
            AutomationProperties.SetLabeledBy(comment, prompt);
            comment.MaxHeight = 155;
            form.Children.Add(comment);
        }
        body.Children.Add(ui.Card(form));
        var destinations = new StackPanel();
        var labels = new Dictionary<RatingSite, TextBlock>();
        var messages = new Dictionary<RatingSite, string>();
        var personal = new Dictionary<RatingSite, string?>();
        var checking = new HashSet<RatingSite>();
        var needsMatch = new HashSet<RatingSite>();
        foreach (var target in targets)
        {
            if (destinations.Children.Count != 0)
                destinations.Children.Add(new Border { Height = 1, Background = ui.Border, Margin = new Thickness(0, 6, 0, 6) });
            var row = new DockPanel();
            var brand = ui.ServiceHeading(target.Name());
            brand.MinWidth = 105;
            DockPanel.SetDock(brand, Dock.Left);
            row.Children.Add(brand);
            var label = ui.Label("", muted: true);
            label.TextAlignment = TextAlignment.Right;
            label.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
            row.Children.Add(label);
            labels.Add(target, label);
            destinations.Children.Add(row);
        }
        var platforms = ui.Card(destinations);
        platforms.Padding = new Thickness(16, 8, 16, 8);
        body.Children.Add(platforms);
        var summary = ui.Label("", muted: true);
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        var layout = new Grid();
        layout.RowDefinitions.Add(new());
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.Children.Add(Ui.Scroll(body));
        var footer = new StackPanel { Margin = new Thickness(26, 4, 26, 18) };
        Grid.SetRow(footer, 1);
        var feedback = Ui.Scroll(summary);
        feedback.MaxHeight = 80;
        footer.Children.Add(feedback);
        bool previewSaved = false;
        void ShowSummary(string text = "", Brush? tone = null)
        {
            previewSaved = false;
            summary.Text = text;
            summary.Foreground = tone ?? ui.Muted;
            feedback.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (feedback.IsVisible) feedback.ScrollToTop();
        }
        ShowSummary();
        layout.Children.Add(footer);
        var window = ui.Window($"爆米花同步 · {heading}", 622, 710, layout, scrollable: false);
        window.MaxHeight = window.Height;
        window.Height = double.NaN;
        window.SizeToContent = SizeToContent.Height;
        bool busy = false;
        bool matching = false;
        int? selection = draft.Stars;
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(exit.Token);
        var windowStop = lifetime.Token;
        Task<EpisodeAudience>? episodeDetails = null;
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var submit = ui.Button("提交评分", primary: true);
        submit.Margin = new Thickness(0, 3, 0, 3);
        var save = ui.Button("保存草稿", (_, _) =>
        {
            if (store.CurrentAccount == account && store.FindDraft(key)?.FullyPublished() != true)
                store.SaveRatingInput(draft, selection, comment?.Text ?? "", false);
            window.Close();
        });
        buttons.Children.Add(save);
        buttons.Children.Add(submit);
        footer.Children.Add(buttons);

        submit.Click += async (_, _) => await SubmitAsync();
        ratingWindows.Add(key, window);
        bool closed = false;
        void OnRatingChanged() => window.Dispatcher.InvokeAsync(() => { if (!closed) Refresh(); }, DispatcherPriority.DataBind);
        void OnModeChanged()
        {
            // A settings window can switch modes while the editor stays open.
            // Never leave a "draft only" notice on an action that now publishes.
            ShowSummary();
            Refresh();
            if (window.IsLoaded && runner.Live && !busy && !matching)
                foreach (var site in targets) _ = LoadPersonalAsync(site);
        }
        SyncModeChanged += OnModeChanged;
        store.RatingsChanged += OnRatingChanged;
        window.Closed += (_, _) =>
        {
            closed = true;
            SyncModeChanged -= OnModeChanged;
            store.RatingsChanged -= OnRatingChanged;
            lifetime.Cancel();
            lifetime.Dispose();
            ratingWindows.Remove(key);
        };
        Task<EpisodeAudience> EpisodeDetails() => episodeDetails ??= trakt.EpisodeAudienceAsync(media, windowStop);

        async Task<AudienceTarget?> ResolveImdbTargetAsync()
        {
            if (media.Kind == Kind.Season && media.ShowId is not > 0) return null;
            var imdb = media.Kind == Kind.Episode ? (await EpisodeDetails()).ImdbId :
                await trakt.ShowImdbAsync(media.ShowId!.Value, windowStop);
            windowStop.ThrowIfCancellationRequested();
            audienceCache.RememberImdb(media, imdb);
            return audienceCache.ImdbTarget(media);
        }

        Task LoadAudienceAsync(RatingSite site)
        {
            if (audience is null || windowStop.IsCancellationRequested) return Task.CompletedTask;
            if (site == RatingSite.Trakt)
                return audience.LoadAsync(site, async () => media.Kind == Kind.Episode
                    ? (await EpisodeDetails()).Score : await trakt.SeasonAudienceAsync(media, windowStop), windowStop);

            var target = site == RatingSite.Douban ? audienceCache.DoubanTarget(media) : audienceCache.ImdbTarget(media);
            var cached = target is null ? null : audienceCache.GetCached(target)?.Score;
            return audience.LoadAsync(site, async () =>
            {
                var resolved = target ?? (site == RatingSite.Imdb ? await ResolveImdbTargetAsync() : null);
                return resolved is null ? null : await audienceCache.GetAsync(resolved, windowStop);
            }, windowStop, cached);
        }

        async Task LoadPersonalAsync(RatingSite site)
        {
            if (!runner.Live || windowStop.IsCancellationRequested || store.CurrentAccount != account ||
                store.FindDraft(key) is not { } current || current.Published(site) || !checking.Add(site)) return;
            messages.Remove(site);
            needsMatch.Remove(site);
            Refresh();
            try
            {
                if (site == RatingSite.Imdb && media.Kind == Kind.Episode && store.WebRatingTarget(current, site) is null)
                    await ResolveImdbTargetAsync();
                if (windowStop.IsCancellationRequested || store.CurrentAccount != account) return;
                if (site != RatingSite.Trakt && store.WebRatingTarget(current, site) is null)
                    needsMatch.Add(site);
                else
                    personal[site] = await CheckPersonalAsync(current, site, windowStop);
            }
            catch (OperationCanceledException) when (windowStop.IsCancellationRequested) { }
            catch (RatingTargetException) { needsMatch.Add(site); }
            catch (Exception error)
            {
                personal[site] = $"查询失败 · {error.Message}";
                if (site == RatingSite.Imdb && store.WebRatingTarget(current, site) is null) needsMatch.Add(site);
            }
            finally
            {
                checking.Remove(site);
                if (!windowStop.IsCancellationRequested) Refresh();
            }
        }

        void RememberTarget(RatingSite site, string target)
        {
            if (site == RatingSite.Imdb) store.Set("imdb:" + key, new Uri(target).Segments[^1].Trim('/'));
            else store.SaveDraft(store.FindDraft(key)! with { DoubanUrl = target });
            needsMatch.Remove(site);
            _ = LoadAudienceAsync(site);
        }

        MatchChoice[] Suggestions(RatingSite site) => WatchSuggestions.ForRating(watch.Busy ? null : watch.View, media, site);

        async Task MatchAsync(RatingSite site)
        {
            if (busy || matching || checking.Contains(site) || store.CurrentAccount != account || windowStop.IsCancellationRequested) return;
            matching = true;
            ShowSummary();
            Refresh();
            try
            {
                var gate = McpGate(site);
                await gate.WaitAsync(windowStop);
                try
                {
                    await using var process = await McpProcess.OpenAsync(site, windowStop);
                    var ratings = new McpRatings(site, process.Client);
                    if (windowStop.IsCancellationRequested || store.CurrentAccount != account) return;
                    var target = RatingMatchWindow.Choose(window, site, media, ratings, windowStop, Suggestions(site));
                    if (target is null || windowStop.IsCancellationRequested || store.CurrentAccount != account ||
                        store.FindDraft(key) is not { } latest || latest.Published(site)) return;
                    RememberTarget(site, target);
                }
                finally { gate.Release(); }
                await LoadPersonalAsync(site);
            }
            catch (OperationCanceledException) when (windowStop.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!windowStop.IsCancellationRequested) ShowSummary(error.Message, ui.Danger);
            }
            finally
            {
                matching = false;
                if (!windowStop.IsCancellationRequested) Refresh();
            }
        }

        bool started = false;
        if (media.Kind == Kind.Season && audienceCache.DoubanTarget(media) is null)
            audience!.ShowDoubanMatch(() => _ = MatchAsync(RatingSite.Douban));
        window.Loaded += (_, _) =>
        {
            if (started || windowStop.IsCancellationRequested) return;
            started = true;
            foreach (var site in targets) _ = LoadPersonalAsync(site);
            if (audience is not null)
                foreach (var site in audience.Sites)
                    if (site != RatingSite.Douban || audienceCache.DoubanTarget(media) is not null) _ = LoadAudienceAsync(site);
        };

        void DrawStars(int? preview = null)
        {
            var score = preview ?? selection;
            for (int i = 0; i < stars.Children.Count; i++)
            {
                var choice = (Button)stars.Children[i];
                bool selected = selection == i + 1;
                choice.IsTabStop = i == (selection ?? 1) - 1;
                choice.Content = score > i ? "★" : "☆";
                choice.Background = score == i + 1 ? ui.Tint : Brushes.Transparent;
                choice.Foreground = score > i ? ui.AccentText : ui.Muted;
                AutomationProperties.SetItemStatus(choice, selected ? "已选中" : "");
            }
            scoreLabel.Text = preview.HasValue && preview != selection ? $"预览 {preview} / 10" :
                selection.HasValue ? $"{selection} / 10" : "— / 10";
        }

        void Refresh()
        {
            if (store.CurrentAccount != account)
            {
                form.IsEnabled = save.IsEnabled = submit.IsEnabled = false;
                audience?.EnableDoubanMatch(false);
                ShowSummary("Trakt 账号已切换，请重新打开评分。", ui.Warning);
                return;
            }
            var current = store.FindDraft(key) ?? draft;
            selection ??= current.Stars;
            DrawStars();
            foreach (var site in targets)
            {
                var label = labels[site];
                label.Foreground = current.Published(site) ? ui.Success : ui.Muted;
                if (current.Published(site)) { label.Text = current.RecordedLabel(site); continue; }
                if (checking.Contains(site)) { label.Text = "正在查询个人评分…"; continue; }
                var platformScore = selection is int value ? $"{site.Stars(value)}/{site.Stars(10)}  ·  " : "";
                var pending = site == RatingSite.Imdb ? current.ImdbCheck?.Label : null;
                var status = selection.HasValue || !personal.ContainsKey(site) ? "待提交" : "未评分";
                label.Text = platformScore + (messages.GetValueOrDefault(site) ?? pending ??
                    (needsMatch.Contains(site) ? "" : personal.GetValueOrDefault(site) ?? status));
                if (needsMatch.Contains(site) && !busy && !matching)
                {
                    var match = new Hyperlink(new Run("匹配条目并查询评分")) { Foreground = ui.AccentText };
                    AutomationProperties.SetName(match, $"匹配{site.Name()}条目并查询评分");
                    match.Click += async (_, _) => await MatchAsync(site);
                    label.Inlines.Add(match);
                }
            }
            bool allDone = current.FullyPublished();
            submit.Content = busy ? "正在提交…" : allDone ? "已评分" : targets.Any(current.Published) ? "提交剩余平台" : "提交评分";
            if (!busy && current.ImdbCheck is { } check)
            {
                submit.Content = check.CanSubmit ? "重新提交评分" :
                    targets.Any(site => site != RatingSite.Imdb && !current.Published(site)) ? "核对 IMDb 并提交其余平台" : "核对 IMDb 评分";
            }
            if (allDone) ShowSummary("所有目标平台均已评分。", ui.Success);
            else if (!runner.Live && summary.Text.Length == 0) ShowSummary("预览模式下，提交评分只会保存草稿。");
            submit.IsEnabled = !busy && !matching && checking.Count == 0 && selection.HasValue && !allDone;
            submit.Visibility = allDone ? Visibility.Collapsed : Visibility.Visible;
            form.IsEnabled = !busy && !allDone;
            save.Content = allDone ? "关闭" : "保存草稿";
            save.IsEnabled = !busy;
            if (comment is not null) comment.IsEnabled = !current.DoubanDone;
            audience?.EnableDoubanMatch(!busy && !matching && !current.DoubanDone);
        }
        void SelectScore(int picked)
        {
            selection = picked;
            messages.Clear();
            ShowSummary();
            Refresh();
        }
        stars.MouseLeave += (_, _) => DrawStars();
        for (int i = 1; i <= 10; i++)
        {
            int picked = i;
            var choice = ui.Button("☆", (_, _) => SelectScore(picked));
            choice.FontFamily = new FontFamily("Segoe UI Symbol");
            choice.FontSize = 23;
            choice.Padding = choice.Margin = choice.BorderThickness = new Thickness(0);
            choice.MinHeight = 40;
            choice.ToolTip = $"{picked} 星";
            AutomationProperties.SetName(choice, $"{picked} 星");
            AutomationProperties.SetHelpText(choice, "用左右方向键调整星级");
            choice.MouseEnter += (_, _) => { if (choice.IsEnabled) DrawStars(picked); };
            choice.PreviewKeyDown += (_, e) =>
            {
                if (Keyboard.Modifiers != ModifierKeys.None) return;
                int next = e.Key switch
                {
                    Key.Left or Key.Down => Math.Max(1, picked - 1),
                    Key.Right or Key.Up => Math.Min(10, picked + 1),
                    Key.Home => 1,
                    Key.End => 10,
                    _ => 0
                };
                if (next == 0) return;
                SelectScore(next);
                stars.Children[next - 1].Focus();
                e.Handled = true;
            };
            stars.Children.Add(choice);
        }
        if (comment is not null) comment.TextChanged += (_, _) =>
        {
            if (!messages.Remove(RatingSite.Douban) && !previewSaved) return;
            if (previewSaved) ShowSummary();
            Refresh();
        };

        async Task SubmitAsync()
        {
            if (busy || matching || checking.Count != 0 || selection is not int score ||
                store.FindDraft(key)?.FullyPublished() == true) return;
            if (account != store.CurrentAccount) { ShowSummary("Trakt 账号已切换，请重新打开评分。", ui.Warning); return; }
            if (!runner.Live)
            {
                draft = store.SaveRatingInput(draft, score, comment?.Text ?? "", false);
                ShowSummary("已保存草稿。在托盘设置中启用实际同步后即可发布。", ui.Success);
                previewSaved = true;
                return;
            }
            var stop = lifetime.Token;
            busy = true;
            messages.Clear();
            ShowSummary();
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
                                if (site == RatingSite.Imdb && viewer is null)
                                    throw new InvalidOperationException("请先在设置中登录 IMDb。");
                                messages[site] = "正在核对条目和评分…";
                                Refresh();
                                await using var process = await McpProcess.OpenAsync(site, stop);
                                var ratings = new McpRatings(site, process.Client);
                                var known = store.WebRatingTarget(attempt, site);
                                bool imdbWriteStarted = false;
                                void Guard()
                                {
                                    CheckDraft();
                                    if (site == RatingSite.Imdb && viewer != McpProcess.ImdbViewer())
                                        throw new InvalidOperationException("IMDb 登录已变化，请重新提交。");
                                }
                                async Task PublishTargetAsync(string target)
                                {
                                    var actual = await ratings.PublishAsync(target, media.Kind, site.Stars(score), draft.Comment, Guard, () =>
                                    {
                                        var check = new ImdbCheck(target, viewer, DateTimeOffset.UtcNow.AddSeconds(8), Guid.NewGuid());
                                        if (!store.UpdateImdbCheck(attempt, target, account, check))
                                            throw new InvalidOperationException("评分或条目已变更，请重新打开。");
                                        attempt = attempt with { ImdbCheck = check };
                                        imdbWriteStarted = true;
                                    }, stop);
                                    Guard();
                                    store.ConfirmWebRating(attempt, site, target, account, actual);
                                }

                                if (known is not null)
                                {
                                    try { await PublishTargetAsync(known); }
                                    catch (RatingTargetException) when (site == RatingSite.Imdb && !imdbWriteStarted) { known = null; }
                                }
                                if (known is null)
                                {
                                    var target = RatingMatchWindow.Choose(window, site, media, ratings, stop, Suggestions(site), submitting: true)
                                        ?? throw new RatingMatchPendingException();
                                    Guard();
                                    RememberTarget(site, target);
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
                    messages[RatingSite.Trakt] = "正在核对个人评分…";
                    Refresh();
                    var delivery = await runner.SendPendingAsync(stop, acquire: true);
                    if (delivery.Health == SyncHealth.AuthorizationRequired) ObserveIncident("trakt", delivery.Health);
                    messages[RatingSite.Trakt] = delivery.Message ?? "等待 Trakt 确认";
                }
                await Task.WhenAll(PublishTraktAsync(), PublishMcpAsync());
                var latest = store.FindDraft(key) ?? draft;
                if (!latest.FullyPublished())
                    ShowSummary(latest.ImdbCheck is { CanSubmit: false, HasMcpSession: true }
                        ? "可以关闭窗口，IMDb 评分会在后台继续核对。" : "草稿已保存，可重试尚未完成的平台。");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error) { ShowSummary(error.Message, ui.Danger); }
            finally { busy = false; if (!stop.IsCancellationRequested) Refresh(); }
        }

        Refresh();
        return window;
    }
}

internal sealed class RatingInboxList : ListBox
{
    private readonly Ui ui;
    private readonly Action<Draft> openRating;
    private readonly Func<Draft, RatingSite, Task<string>>? check;

    public RatingInboxList(Ui ui, Action<Draft> openRating, Func<Draft, RatingSite, Task<string>>? check)
    {
        this.ui = ui;
        this.openRating = openRating;
        this.check = check;
        AutomationProperties.SetName(this, "待评分作品");
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        VirtualizingPanel.SetIsVirtualizing(this, true);
        VirtualizingPanel.SetVirtualizationMode(this, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(this, ScrollUnit.Pixel);
        ScrollViewer.SetCanContentScroll(this, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(this, ScrollBarVisibility.Disabled);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SelectedItem is Draft draft && e.OriginalSource is ListBoxItem)
        {
            openRating(draft);
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override DependencyObject GetContainerForItemOverride() =>
        new ListBoxItem { HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0) };

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        if (element is not ListBoxItem container || item is not Draft draft) return;
        var row = new DockPanel();
        var open = ui.Button(draft.Stars.HasValue ? "继续评分" : "评分", (_, _) => openRating(draft));
        open.Margin = new Thickness(12, 0, 0, 0);
        open.VerticalAlignment = VerticalAlignment.Center;
        open.MinWidth = 86;
        open.Foreground = ui.AccentText;
        open.Background = ui.Tint;
        open.BorderBrush = Brushes.Transparent;
        AutomationProperties.SetName(open, $"为「{draft.Media.Label}」评分");
        DockPanel.SetDock(open, Dock.Right);
        row.Children.Add(open);
        var title = ui.Label(draft.Media.Label, 17);
        title.FontWeight = FontWeights.SemiBold;
        var status = ui.Label(Status(draft), 13, muted: true);
        row.Children.Add(new StackPanel { Children = { title, status } });
        var card = ui.Card(row);
        card.Padding = new Thickness(16, 10, 14, 10);
        card.Margin = new Thickness(0, 4, 0, 4);
        container.Content = card;
        if (check is not null)
        {
            var messages = new Dictionary<RatingSite, string>();
            async Task LoadAsync(RatingSite site)
            {
                messages[site] = "查询中…";
                status.Text = Status(draft, messages);
                try { messages[site] = await check(draft, site); }
                catch (Exception) { messages[site] = "查询失败"; }
                status.Text = Status(draft, messages);
            }
            foreach (var site in RatingSites.For(draft.Media.Kind))
                if (!draft.Published(site)) _ = LoadAsync(site);
        }
    }

    internal static string Status(Draft draft, Dictionary<RatingSite, string>? messages = null)
    {
        var input = !draft.FullyPublished() && draft.Stars is int stars ? $"草稿 {stars}/10 · " : "";
        return input + string.Join(" · ", RatingSites.For(draft.Media.Kind).Select(site => site.Name() + " " +
            (draft.Published(site) ? draft.RecordedLabel(site) :
                messages?.GetValueOrDefault(site) ?? (site == RatingSite.Imdb ? draft.ImdbCheck?.Label : null) ?? "待核对")));
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        if (element is ListBoxItem container) container.ClearValue(ContentControl.ContentProperty);
        base.ClearContainerForItemOverride(element, item);
    }
}
