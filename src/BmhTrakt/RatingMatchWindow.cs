using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace BmhTrakt;

internal static class RatingMatchWindow
{
    public static string? Choose(Window owner, RatingSite site, Media media, McpRatings ratings, CancellationToken stop)
    {
        var ui = new Ui();
        var body = ui.Body();
        body.Children.Add(ui.Label("选择 " + site.Name() + " 条目", 23));
        body.Children.Add(ui.Label(media.Label));
        var query = ui.Input(media.RatingSearch());
        var search = ui.Button("搜索");
        var results = new ListBox { MinHeight = 100, MaxHeight = 180, DisplayMemberPath = nameof(RatingCandidate.Label) };
        var link = ui.Input();
        var confirm = ui.Button("核对条目", primary: true);
        var message = ui.Label("", muted: true);
        body.Children.Add(query);
        body.Children.Add(search);
        body.Children.Add(results);
        body.Children.Add(ui.Label("也可以粘贴官方条目链接", muted: true));
        body.Children.Add(link);
        body.Children.Add(message);
        body.Children.Add(confirm);
        var window = ui.Window("爆米花同步 · 选择条目", 650, 625, body);
        window.Owner = owner;
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = lifetime.Token;
        bool closed = false;
        string? target = null;
        window.Closed += (_, _) => { closed = true; lifetime.Cancel(); };
        using var registration = stop.Register(() => window.Dispatcher.InvokeAsync(() => { if (!closed) window.Close(); }));

        async Task RunAsync(Func<Task> action)
        {
            if (!search.IsEnabled) return;
            search.IsEnabled = confirm.IsEnabled = false;
            try { await action(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { if (!closed) message.Text = error.Message; }
            finally { if (!closed) search.IsEnabled = confirm.IsEnabled = true; }
        }

        Task SearchAsync() => RunAsync(async () =>
        {
            if (query.Text.Trim() is not { Length: > 0 } text)
            {
                message.Text = "请输入要搜索的标题。";
                return;
            }
            message.Text = "正在搜索…";
            results.ItemsSource = null;
            var found = await ratings.SearchAsync(text, token);
            if (closed) return;
            results.ItemsSource = found;
            message.Text = found.Count == 0 ? "未找到条目，可修改关键词或粘贴链接。" : "请选择准确的条目。";
        });

        results.SelectionChanged += (_, _) =>
        {
            if (results.SelectedItem is RatingCandidate candidate) link.Text = candidate.Target;
        };
        search.Click += async (_, _) => await SearchAsync();
        window.Loaded += async (_, _) => await SearchAsync();
        confirm.Click += async (_, _) => await RunAsync(async () =>
        {
            if (site.Subject(link.Text.Trim()) is not string url)
            {
                message.Text = "请填写有效的官方作品页链接。";
                return;
            }
            message.Text = "正在核对条目…";
            var item = await ratings.IdentifyAsync(url, media.Kind, token);
            if (closed) return;
            if (MessageBox.Show(window, $"「{media.Label}」对应下面这个条目吗？\n\n{item.Label}",
                    window.Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            {
                target = item.Target;
                window.Close();
            }
            else message.Text = "请选择对应的条目。";
        });
        window.ShowDialog();
        stop.ThrowIfCancellationRequested();
        return target;
    }
}
