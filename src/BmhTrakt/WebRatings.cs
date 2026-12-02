using System;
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
        await browser.VisitAsync(site.Account(), stop);
        var result = await ReadyAsync(browser, () => browser.ReadAsync("account", stop), stop);
        return new("可达", result.State switch
        {
            "signedIn" => "应用内已登录", "signedOut" => "应用内未登录",
            "challenge" => "网站要求验证", _ => "暂时无法验证应用内登录"
        }, DateTimeOffset.Now);
    }

    private static async Task<bool> SignInAsync(SiteBrowser browser, RatingSite site, CancellationToken stop)
    {
        await browser.VisitAsync(site.Login(), stop);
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

        await browser.VisitAsync(site.Search(media), stop);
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
            await browser.VisitAsync(site.Search(media), stop);
        }
    }

    public static async Task PublishAsync(SiteBrowser browser, RatingSite site, string target, int stars,
        string comment, Action checkDraft, CancellationToken stop)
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

        await browser.VisitAsync(target, stop);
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
            await browser.VisitAsync(target, stop);
            form = await OpenForm();
        }
        if (form.State == "saved") return;
        if (form.State != "form") throw new InvalidOperationException("网站的个人评分控件暂不可用");
        if ((await Step("fill")).State != "filled") throw new InvalidOperationException("网站未接受星级或短评");
        if ((await Step("send")).State != "sent") throw new InvalidOperationException("网站未接受评分提交");
        var settled = await Step("settle");
        if (settled.State == "rejected") throw new InvalidOperationException("网站未接受评分或短评");

        // An optimistic UI update, a closed dialog, and an HTTP 200 are all
        // insufficient. Read the personal rating from a freshly loaded title.
        await browser.VisitAsync(target, stop);
        if ((await OpenForm()).State != "saved")
            throw new InvalidOperationException("尚未从网站回读到这次评分，可稍后重试");
    }
}
