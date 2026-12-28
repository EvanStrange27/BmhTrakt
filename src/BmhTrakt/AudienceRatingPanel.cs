using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace BmhTrakt;

internal sealed class AudienceRatingPanel : StackPanel
{
    private sealed class RatingRow(Ui ui, Grid row, TextBlock value, string description)
    {
        public int LoadVersion { get; set; }
        public void Show(string text, int? episodeCount = null, bool scored = false)
        {
            value.Text = text;
            value.FontWeight = scored ? FontWeights.SemiBold : FontWeights.Normal;
            value.Foreground = scored ? ui.Text : ui.Muted;
            row.ToolTip = episodeCount is int count ? $"{description}（{count} 集参与计算）" : description;
            AutomationProperties.SetName(value, $"{row.ToolTip} {text}");
        }

        public Hyperlink ShowMatch(Action match)
        {
            Show("");
            var link = new Hyperlink(new Run("待匹配")) { Foreground = ui.AccentText, ToolTip = "选择豆瓣整季条目" };
            AutomationProperties.SetName(link, "选择豆瓣整季条目");
            link.Click += (_, _) => match();
            value.Inlines.Add(link);
            AutomationProperties.SetName(value, $"{description} 待匹配");
            return link;
        }
    }

    private readonly Dictionary<RatingSite, RatingRow> rows = new();
    private Hyperlink? doubanMatch;
    public IEnumerable<RatingSite> Sites => rows.Keys;

    public AudienceRatingPanel(Ui ui, Kind kind)
    {
        Width = 112;
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(14, 0, 0, 0);
        Grid.SetIsSharedSizeScope(this, true);
        RatingSite[] sites = kind == Kind.Season ? [RatingSite.Trakt, RatingSite.Imdb, RatingSite.Douban]
            : [RatingSite.Trakt, RatingSite.Imdb];
        foreach (var site in sites)
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2), Background = Brushes.Transparent };
            row.ColumnDefinitions.Add(new());
            row.ColumnDefinitions.Add(new() { Width = new GridLength(24) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto, SharedSizeGroup = "AudienceScore" });
            var icon = ui.ServiceIcon(site.Name(), 24);
            Grid.SetColumn(icon, 1);
            row.Children.Add(icon);
            var value = ui.Label("", 15);
            value.Margin = new Thickness(8, 0, 0, 0);
            value.HorizontalAlignment = HorizontalAlignment.Left;
            value.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetAutomationId(value, $"Audience{site}");
            Grid.SetColumn(value, 2);
            row.Children.Add(value);
            Children.Add(row);
            var description = site == RatingSite.Imdb && kind == Kind.Season ? "IMDb 本季单集均分" : site.Name() + " 观众评分";
            var display = new RatingRow(ui, row, value, description);
            display.Show("加载中…");
            rows.Add(site, display);
        }
    }

    public void ShowDoubanMatch(Action match) => doubanMatch = rows[RatingSite.Douban].ShowMatch(match);

    public void EnableDoubanMatch(bool enabled)
    {
        if (doubanMatch is not null) doubanMatch.IsEnabled = enabled;
    }

    public async Task LoadAsync(RatingSite site, Func<Task<AudienceScore?>> read, CancellationToken stop, AudienceScore? cached = null)
    {
        if (stop.IsCancellationRequested) return;
        var row = rows[site];
        int version = ++row.LoadVersion;
        if (site == RatingSite.Douban) doubanMatch = null;
        if (cached is null) row.Show("加载中…");
        else ShowScore(row, cached);
        AudienceScore? score;
        try { score = await read(); }
        catch (Exception) { score = null; }
        if (stop.IsCancellationRequested || version != row.LoadVersion) return;
        ShowScore(row, score ?? cached);
    }

    private static void ShowScore(RatingRow row, AudienceScore? score)
    {
        string text = score?.Value is decimal value
            ? Math.Round(value, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture)
            : score is null ? "暂不可用" : "暂无评分";
        row.Show(text, score?.EpisodeCount, scored: score?.Value is not null);
    }
}
