using System;
using System.Collections.Generic;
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
                var status = string.Join(" · ", RatingSites.For(draft.Media.Kind).Select(s =>
                    s.Name() + (draft.Published(s) ? " 已提交" : " 待提交")));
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
        if (ratingWindows.TryGetValue(original.Media.Key, out var visible)) { visible.Activate(); return; }
        var window = CreateRatingWindow(original);
        window.Show();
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
        body.Children.Add(ui.Label(heading, muted: true));
        body.Children.Add(ui.Label(media.Label, 24));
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
        int? selection = draft.Stars;
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(exit.Token);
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
        window.Closed += (_, _) =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
            ratingWindows.Remove(key);
        };
        void Refresh()
        {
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
                labels[site].Text = platformScore + (current.Published(site) ? "已提交" : messages.GetValueOrDefault(site, "待提交"));
            }
            bool allDone = current.FullyPublished();
            submit.Content = busy ? "正在提交…" : allDone ? "已提交" : targets.Any(current.Published) ? "提交剩余平台" : "提交评分";
            submit.IsEnabled = !busy && selection.HasValue && !allDone;
            form.IsEnabled = save.IsEnabled = !busy;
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
            if (busy || selection is not int score) return;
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
                        current.Stars != score || current.Comment != draft.Comment)
                        throw new InvalidOperationException("评分或同步设置已变更，请重新提交");
                }
                async Task PublishWebAsync()
                {
                    foreach (var site in targets.Where(site => site != RatingSite.Trakt && !draft.Published(site)))
                    {
                        try
                        {
                            CheckDraft();
                            messages[site] = "正在核对条目和评分…";
                            Refresh();
                            var imdb = store.Get("imdb:" + key) ?? media.Imdb;
                            var known = site == RatingSite.Imdb ? RatingSites.ImdbTitle(imdb) : draft.DoubanUrl;
                            using var browser = new SiteBrowser(site, window);
                            await browser.StartAsync(stop);
                            var target = await WebRatings.ResolveAsync(browser, site, media, known, imdb, stop);
                            CheckDraft();
                            if (site == RatingSite.Imdb) store.Set("imdb:" + key, new Uri(target).Segments[^1].Trim('/'));
                            else store.SaveDraft(store.FindDraft(key)! with { DoubanUrl = target });
                            await WebRatings.PublishAsync(browser, site, target, site.Stars(score), draft.Comment, CheckDraft, stop);
                            store.ConfirmWebRating(draft, site, target, account);
                            SaveService(site.Name(), new("可达", "应用内已登录", DateTimeOffset.Now));
                        }
                        catch (Exception error) when (!stop.IsCancellationRequested)
                        {
                            messages[site] = error is TimeoutException ? "连接超时，可重试" : error.Message;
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
                await Task.WhenAll(PublishTraktAsync(), PublishWebAsync());
                summary.Text = (store.FindDraft(key) ?? draft).FullyPublished()
                    ? "评分已提交到所有目标平台。" : "草稿已保存，可重试尚未完成的平台。";
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error) { summary.Text = error.Message; }
            finally { busy = false; if (!stop.IsCancellationRequested) Refresh(); }
        }

        Refresh();
        return window;
    }
}
