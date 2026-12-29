using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace BmhTrakt;

internal sealed class MatchPicker : StackPanel
{
    private readonly Ui ui;
    private readonly TextBox query, target;
    private readonly Button search;
    private readonly ListBox results;
    private readonly TextBlock status;
    private readonly Func<string, CancellationToken, Task<MatchChoice[]>> find;
    private readonly Func<MatchChoice, CancellationToken, Task<MatchChoice[]>>? seasons;
    private CancellationTokenSource? active;
    public event Action? Accepted;

    public MatchPicker(Ui ui, RatingSite site, TextBox target, string title,
        Func<string, CancellationToken, Task<MatchChoice[]>> find,
        Func<MatchChoice, CancellationToken, Task<MatchChoice[]>>? seasons = null,
        MatchChoice[]? local = null, int height = 116)
    {
        this.ui = ui;
        this.target = target;
        this.find = find;
        this.seasons = seasons;
        query = ui.Input(title);
        var field = ui.Search(query, $"搜索 {site.Name()} 片名");
        search = ui.Button("搜索", async (_, _) => await SearchAsync());
        search.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(search, Dock.Right);
        Children.Add(new DockPanel { Margin = new Thickness(0, 0, 0, 6), Children = { search, field } });
        results = new ListBox { Height = height };
        AutomationProperties.SetName(results, site.Name() + " 匹配候选");
        ScrollViewer.SetHorizontalScrollBarVisibility(results, ScrollBarVisibility.Disabled);
        status = ui.Label("", 13, true);
        status.TextAlignment = TextAlignment.Center;
        status.VerticalAlignment = VerticalAlignment.Center;
        status.IsHitTestVisible = false;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        Children.Add(new Grid { Children = { results, status } });

        search.IsEnabled = !string.IsNullOrWhiteSpace(query.Text);
        query.TextChanged += (_, _) => search.IsEnabled = !string.IsNullOrWhiteSpace(query.Text);
        query.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter || !search.IsEnabled) return;
            e.Handled = true;
            await SearchAsync();
        };
        results.SelectionChanged += async (_, _) =>
        {
            if (results.SelectedItem is not ListBoxItem { Tag: MatchChoice candidate }) return;
            if (candidate.ShowId.HasValue && seasons is not null)
            {
                target.Clear();
                await LoadAsync(token => seasons(candidate, token), true);
            }
            else target.Text = candidate.Target;
        };
        results.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Accepted is null || results.SelectedItem is null) return;
            e.Handled = true;
            Accepted.Invoke();
        };
        if (local is { Length: > 0 }) Display(local);
        IsVisibleChanged += async (_, _) =>
        {
            if (!IsVisible) { Cancel(); return; }
            if (results.Items.Count == 0) await SearchAsync();
        };
        Loaded += (_, _) => target.TextChanged += TargetChanged;
        Unloaded += (_, _) => { target.TextChanged -= TargetChanged; Cancel(); };
    }

    private void TargetChanged(object sender, TextChangedEventArgs e)
    {
        if (results.SelectedItem is ListBoxItem { Tag: MatchChoice item } && target.Text != item.Target)
            results.SelectedItem = null;
    }

    public void Cancel()
    {
        var request = active;
        active = null;
        if (request is not null) status.Text = "可重新搜索或直接粘贴链接。";
        request?.Cancel();
    }

    internal Task SearchAsync()
    {
        var text = query.Text.Trim();
        return text.Length == 0 ? Task.CompletedTask : LoadAsync(token => find(text, token), false);
    }

    private async Task LoadAsync(Func<CancellationToken, Task<MatchChoice[]>> load, bool pickingSeason)
    {
        Cancel();
        using var request = new CancellationTokenSource();
        active = request;
        if (results.SelectedItem is ListBoxItem { Tag: MatchChoice choice } && target.Text == choice.Target)
            target.Clear();
        results.Items.Clear();
        status.Foreground = ui.Muted;
        status.Text = pickingSeason ? "正在读取季度…" : "正在搜索候选…";
        try
        {
            var choices = await load(request.Token);
            if (active != request) return;
            if (choices.Length > 0) Display(choices);
            else status.Text = pickingSeason ? "没有可选的季度，请重新搜索或粘贴链接。" : "没有找到候选，可换个片名或直接粘贴链接。";
        }
        catch (Exception) when (active != request) { }
        catch (Exception error)
        {
            status.Foreground = ui.Danger;
            status.Text = error is WatchFailure or RatingToolException ? error.Message :
                "暂时无法读取候选，可重试或直接粘贴链接。";
        }
        finally { if (active == request) active = null; }
    }

    private void Display(MatchChoice[] choices)
    {
        status.Text = "";
        foreach (var choice in choices)
        {
            var label = ui.Label(choice.Title);
            label.Margin = new Thickness(0);
            label.Inlines.Add(new Run("    " + choice.Detail) { Foreground = ui.Muted, FontSize = 13 });
            var item = new ListBoxItem { Content = label, Tag = choice, ToolTip = choice.Target, Padding = new Thickness(8, 5, 8, 5) };
            AutomationProperties.SetName(item, $"{choice.Title} · {choice.Detail}");
            item.MouseDoubleClick += (_, _) => { if (item.IsSelected) Accepted?.Invoke(); };
            results.Items.Add(item);
        }
    }
}
