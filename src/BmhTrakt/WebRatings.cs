using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace BmhTrakt;

internal sealed class RatingMatchPendingException() : Exception("等待选择对应条目");

internal static class WebRatings
{
    // Public pages can briefly pass through a verification document on a normal
    // navigation. Give the site time to finish before showing the user a prompt.
    private static async Task<PageReply> ReadyAsync(SiteBrowser browser, Func<Task<PageReply>> read, CancellationToken stop)
    {
        var grace = Environment.TickCount64 + 6000;
        return await browser.UntilReadyAsync(async () =>
        {
            var state = await read();
            return state.State == "challenge" && Environment.TickCount64 < grace ? new("wait") : state;
        }, stop);
    }

    public static async Task<ServiceCheck> AccountAsync(RatingSite site, Window? owner, bool interactive, CancellationToken stop)
    {
        using var browser = new SiteBrowser(site, owner);
        await browser.StartAsync(stop);
        if (interactive) await SignInAsync(browser, site, stop);
        await browser.VisitAsync(site.Account(), stop, readWhileLoading: site == RatingSite.Imdb);
        var result = await ReadyAsync(browser, () => browser.ReadAsync("account", stop), stop);
        return new("可达", result.State switch
        {
            "signedIn" => "应用内已登录", "signedOut" => "应用内未登录",
            "challenge" => "网站要求验证", _ => "暂时无法验证应用内登录"
        }, DateTimeOffset.Now);
    }

    private static async Task<bool> SignInAsync(SiteBrowser browser, RatingSite site, CancellationToken stop)
    {
        await browser.VisitAsync(site.Login(), stop, readWhileLoading: site == RatingSite.Imdb);
        return await browser.AskAsync($"请在此窗口登录{site.Name()}，完成后继续。", "登录后继续", null, stop) is not null;
    }

    public static async Task<string> ResolveAsync(SiteBrowser browser, RatingSite site, Media media,
        string? knownTarget, string? movieImdb, CancellationToken stop)
    {
        if (site.Subject(knownTarget) is string known) return known;
        if (site == RatingSite.Douban && media.Kind == Kind.Movie && RatingSites.ImdbTitle(movieImdb) is not null)
        {
            await browser.VisitAsync(site.Search(media, movieImdb), stop);
            var search = await ReadyAsync(browser, () => browser.ReadAsync("search", stop), stop);
            if (search.State == "candidate" && site.Subject(search.Value) is string candidate)
            {
                await browser.VisitAsync(candidate, stop);
                var identity = await ReadyAsync(browser, () => browser.ReadAsync("identify", stop, candidate,
                    expectedImdb: movieImdb), stop);
                if (identity.State == "exact") return candidate;
            }
        }

        await browser.VisitAsync(site.Search(media), stop, readWhileLoading: site == RatingSite.Imdb);
        var message = $"请选择与「{media.Label}」对应的" + (media.Kind switch
        {
            Kind.Season => "独立季条目。", Kind.Episode => "单集条目。", _ => "电影条目。"
        });
        while (true)
        {
            var selection = await browser.AskAsync(message, "选用当前条目", url => site.Subject(url) is not null, stop);
            if (site.Subject(selection) is not string target) throw new RatingMatchPendingException();
            var identity = await ReadyAsync(browser, () => browser.ReadAsync("identify", stop, target), stop);
            if (identity.State == "kind" && identity.Value == media.Kind.ToString()) return target;
            message = $"此页未能确认为「{media.Label}」的对应条目，请重新选择。";
            await browser.VisitAsync(site.Search(media), stop, readWhileLoading: site == RatingSite.Imdb);
        }
    }

    public static async Task<PageReply> PublishAsync(SiteBrowser browser, RatingSite site, string target, int stars,
        string comment, Action checkDraft, CancellationToken stop, Action<string?>? beforeImdbSend = null,
        CancellationToken? receiptLifetime = null)
    {
        Task<PageReply> Step(string operation) => ReadyAsync(browser, () =>
        {
            if (operation == "send") checkDraft();
            return browser.ReadAsync(operation, stop, target, stars, site == RatingSite.Douban ? comment : "");
        }, stop);
        async Task<PageReply> OpenForm()
        {
            var view = await Step("open");
            return view.State == "opening" ? await Step("inspect") : view;
        }

        await browser.VisitAsync(target, stop, readWhileLoading: site == RatingSite.Imdb);
        var form = await OpenForm();
        bool requestedLogin = false, requestedVerification = false;
        while (form.State is "login" or "challenge")
        {
            if (form.State == "login")
            {
                if (requestedLogin || !await SignInAsync(browser, site, stop))
                    throw new InvalidOperationException("等待应用内登录");
                requestedLogin = true;
            }
            else
            {
                if (requestedVerification || await browser.AskAsync("请完成网站的访问验证。", "验证后继续", null, stop) is null)
                    throw new InvalidOperationException("等待网站验证");
                requestedVerification = true;
            }
            await browser.VisitAsync(target, stop, readWhileLoading: site == RatingSite.Imdb);
            form = await OpenForm();
        }
        if (form.State == "saved") return form;
        if (form.State != "form") throw new InvalidOperationException("网站的个人评分控件暂不可用");
        if ((await Step("fill")).State != "filled") throw new InvalidOperationException("网站未接受星级或短评");
        if (site == RatingSite.Imdb)
        {
            if ((await Step("ready")).State != "ready") throw new InvalidOperationException("IMDb 评分按钮尚未就绪");
            var viewer = await ViewerAsync(browser, stop);
            if (viewer is null)
            {
                // A redirect from the account shortcut also identifies the viewer if the title has no profile link.
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(stop);
                lookup.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    using var self = browser.SameProfile();
                    await self.StartAsync(lookup.Token);
                    await self.VisitAsync("https://www.imdb.com/list/ratings/", lookup.Token, readWhileLoading: true);
                    viewer = await ViewerAsync(self, lookup.Token);
                }
                catch (Exception) when (!stop.IsCancellationRequested) { }
            }
            using var receipt = new ImdbReceipt(browser.Core, target, stars);
            checkDraft();
            beforeImdbSend?.Invoke(viewer);
            // The intent is durable before the only click. The short receipt wait can outlive the editor.
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(receiptLifetime ?? stop);
            quick.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var clicked = await browser.ReadAsync("send", quick.Token, target, stars);
                if (clicked.State != "sent")
                    return clicked.State is "rejected" or "login" or "challenge" ? clicked : new("pending");
                while (true)
                {
                    if (receipt.Result.IsCompletedSuccessfully) return await receipt.Result;
                    var message = await browser.ReadAsync("receipt", quick.Token, target, stars);
                    if (message.State is "saved" or "rejected" or "login" or "challenge") return message;
                    await Task.WhenAny(receipt.Result, Task.Delay(160, quick.Token));
                }
            }
            catch (Exception) when (!(receiptLifetime ?? stop).IsCancellationRequested)
            {
                return receipt.Result.IsCompletedSuccessfully ? await receipt.Result : new("pending");
            }
        }
        if ((await Step("send")).State != "sent") throw new InvalidOperationException("网站未接受评分提交");
        var settled = await Step("settle");
        if (settled.State == "rejected") throw new InvalidOperationException("网站未接受评分或短评");

        // Douban also verifies the published short comment.
        await browser.VisitAsync(target, stop);
        if ((await OpenForm()).State != "saved")
            throw new InvalidOperationException("尚未从网站回读到这次评分，可稍后重试");
        return new("saved");
    }

    private static async Task<string?> ViewerAsync(SiteBrowser browser, CancellationToken stop)
    {
        var viewer = await browser.UntilReadyAsync(() => browser.ReadAsync("viewer", stop), stop, seconds: 3);
        return viewer.State == "viewer" ? viewer.Value : null;
    }

    public static async Task<PageReply> VerifyImdbAsync(SiteBrowser browser, Draft draft, bool interactive, CancellationToken stop)
    {
        var check = draft.ImdbCheck!;
        async Task<PageReply> ReadPage(string url, string operation)
        {
            try { await browser.VisitAsync(url, stop, readWhileLoading: true); }
            catch (Exception e) when (e is TimeoutException or IOException) { return new("wait"); }
            PageReply? last = null;
            var result = await browser.UntilReadyAsync(async () =>
            {
                last = await browser.ReadAsync(operation, stop, check.Target);
                // The signed-in header may render before IMDb replaces its initial empty "Rate" button.
                return last.State == "unrated" ? new("wait") : last;
            }, stop, seconds: 8);
            return result.State == "wait" && last?.State == "unrated" ? last : result;
        }
        async Task<bool> SameViewer()
        {
            if (check.Viewer is null) return check.Legacy || interactive;
            return await ViewerAsync(browser, stop) == check.Viewer;
        }
        var detail = await ReadPage(check.Target, "personal");
        if (interactive && detail.State is "login" or "challenge")
        {
            bool ready = detail.State == "login" ? await SignInAsync(browser, RatingSite.Imdb, stop) :
                await browser.AskAsync("请完成 IMDb 的访问验证。", "验证后继续", null, stop) is not null;
            if (ready) detail = await ReadPage(check.Target, "personal");
        }
        if (detail.State is "login" or "challenge") return detail;
        bool trustedDetail = detail.State is "score" or "unrated" && await SameViewer();
        if (detail.State == "score" && trustedDetail) return detail;
        if (draft.Media.Kind == Kind.Episode && draft.Media.Season is int season && detail.State == "wait")
        {
            var link = await browser.ReadAsync("seasonPage", stop, check.Target);
            if (link.State == "seasonPage" && Uri.TryCreate(link.Value, UriKind.Absolute, out var url) &&
                url.Scheme == "https" && url.Host == "www.imdb.com" && url.IsDefaultPort)
            {
                var card = await ReadPage(url.GetLeftPart(UriPartial.Path) + "?season=" + season, "personal");
                if (card.State == "score" && await SameViewer()) return card;
            }
        }
        // Always use the signed-in user's shortcut. An absent list row is not evidence that an existing vote was deleted.
        var listed = await ReadPage("https://www.imdb.com/list/ratings/", "list");
        if (listed.State is "login" or "challenge") return listed;
        if (!await SameViewer()) return new("viewer");
        var pages = new HashSet<string>(StringComparer.Ordinal) { browser.Url };
        while (listed.State == "wait")
        {
            var more = await browser.ReadAsync("moreRatings", stop);
            if (more.State == "next" && more.Value is string next && pages.Add(next))
                listed = await ReadPage(next, "list");
            else if (more.State == "more")
                listed = await browser.UntilReadyAsync(() => browser.ReadAsync("list", stop, check.Target), stop, seconds: 3);
            else break;
        }
        if (listed.State is "login" or "challenge") return listed;
        if (listed.State == "score") return listed;
        return trustedDetail ? detail : new("wait");
    }
}
