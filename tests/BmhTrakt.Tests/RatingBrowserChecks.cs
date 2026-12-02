using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using BmhTrakt;
using Microsoft.Web.WebView2.Core;

internal static class RatingBrowserChecks
{
    private const string Imdb = "https://www.imdb.com/title/tt0000999/";
    private const string Douban = "https://movie.douban.com/subject/10001/";

    // A browser with its own temporary profile. Every web request receives a
    // local fixture, including subresources, so there are no real site writes.
    public static Task RunAsync(Action<bool, string> check)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                var profile = Directory.CreateTempSubdirectory("BmhTrakt-rating-");
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                    await VerifyAsync(profile.FullName, check, timeout.Token);
                    finished.TrySetResult();
                }
                catch (Exception error) { finished.TrySetException(error); }
                finally
                {
                    for (int i = 0; i < 12; i++)
                    {
                        try { profile.Delete(true); break; }
                        catch (IOException) { await Task.Delay(150); }
                        catch (UnauthorizedAccessException) { await Task.Delay(150); }
                    }
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return finished.Task;
    }

    private static async Task VerifyAsync(string profile, Action<bool, string> check, CancellationToken stop)
    {
        using var imdb = new SiteBrowser(RatingSite.Imdb, profile: profile);
        using var douban = new SiteBrowser(RatingSite.Douban, profile: profile);
        foreach (var web in new[] { imdb, douban })
        {
            await web.StartAsync(stop);
            web.Core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            web.Core.WebResourceRequested += (_, args) =>
            {
                var url = new Uri(args.Request.Uri);
                var body = url.Host switch
                {
                    "search.douban.com" => """<div class="item-root"><a class="title-text" href="https://movie.douban.com/subject/10001/">Film</a></div>""",
                    "movie.douban.com" => DoubanPage,
                    "www.imdb.com" when url.AbsolutePath == "/registration/accountsettings/" =>
                        """<nav><label class="imdb-header__account-toggle--logged-in">Account</label><a hidden data-testid="imdbHeader-userMenuSignOut" href="/registration/logout/">Sign out</a></nav>""",
                    "www.imdb.com" when url.AbsolutePath == "/registration/signin/" =>
                        """<nav><a class="imdb-header__signin-text" href="/registration/signin/">Sign in</a></nav>""",
                    "www.imdb.com" when url.AbsolutePath == "/user/ur0000999/" => "<main><h1>Public profile</h1></main>",
                    "www.imdb.com" => ImdbPage,
                    _ => ""
                };
                args.Response = web.Core.Environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(body)),
                    200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
            };
        }
        await imdb.VisitAsync(RatingSite.Imdb.Account(), stop);
        check((await imdb.ReadAsync("account", stop)).State == "signedIn", "current IMDb account controls identify a signed-in session");
        await imdb.VisitAsync("https://www.imdb.com/registration/signin/", stop);
        check((await imdb.ReadAsync("account", stop)).State == "signedOut", "the sign-in page still identifies a guest");
        await imdb.VisitAsync("https://www.imdb.com/user/ur0000999/", stop);
        check((await imdb.ReadAsync("account", stop)).State == "wait", "a public profile alone does not attest a login");
        var movie = new Media(Kind.Movie, 1, "Film", Imdb: "tt0000999");
        string target = await WebRatings.ResolveAsync(douban, RatingSite.Douban, movie, null, movie.Imdb, stop);
        check(target == Douban, "automatic movie match checks the IMDb ID on the Douban subject");
        check((await douban.ReadAsync("identify", stop, target, expectedImdb: "tt1234567")).State == "ambiguous",
            "a single search result with the wrong IMDb ID does not qualify");
        const string comment = "九星！\n\"引号\" </script> & emoji 🎬";
        await WebRatings.PublishAsync(imdb, RatingSite.Imdb, Imdb, 9, comment, () => { }, stop);
        await WebRatings.PublishAsync(douban, RatingSite.Douban, Douban, RatingSite.Douban.Stars(9), comment, () => { }, stop);
        async Task<string?> Read(SiteBrowser web, string key) =>
            JsonSerializer.Deserialize<string>(await web.Core.ExecuteScriptAsync("localStorage.getItem(" + JsonSerializer.Serialize(key) + ")"));
        check(await Read(imdb, "score") == "9" && await Read(douban, "score") == "5" &&
            await Read(douban, "comment") == comment, "live DOM controls receive the shared score and exact optional text");
        check((await imdb.ReadAsync("account", stop)).State == "signedIn" &&
            (await douban.ReadAsync("account", stop)).State == "signedIn", "in-app account state uses the same authenticated DOM");
        await WebRatings.PublishAsync(imdb, RatingSite.Imdb, Imdb, 9, "", () => { }, stop);
        await WebRatings.PublishAsync(douban, RatingSite.Douban, Douban, 5, comment, () => { }, stop);
        check(await Read(imdb, "writes") == "1" && await Read(douban, "writes") == "1",
            "retry reads persisted scores without another form submission");
        await WebRatings.PublishAsync(imdb, RatingSite.Imdb, Imdb, 10, "", () => { }, stop);
        check(await Read(imdb, "score") == "10", "ten stars select the tenth button even with an out-of-ten label");
        await WebRatings.PublishAsync(douban, RatingSite.Douban, Douban, 4, "", () => { }, stop);
        check(await Read(douban, "comment") == comment && await Read(douban, "score") == "4", "stars alone preserve a previous Douban comment");
        await imdb.Core.ExecuteScriptAsync("localStorage.setItem('reject','1')");
        bool rejected = false;
        try { await WebRatings.PublishAsync(imdb, RatingSite.Imdb, Imdb, 7, "", () => { }, stop); }
        catch (InvalidOperationException) { rejected = true; }
        check(rejected && await Read(imdb, "score") == "10", "an optimistic update rejected by the server is never acknowledged");
    }

    private const string ImdbPage = """
        <!doctype html><meta charset="utf-8"><header><button class="imdb-header__account-toggle">Profile</button></header>
        <main><h1>Film</h1><div data-testid="hero-rating-bar__user-rating"><button id="personal"></button></div></main>
        <script>
        personal.textContent = localStorage.score ? localStorage.score + '/10' : 'Rate';
        personal.onclick = () => {
          const dialog = document.createElement('div'); dialog.setAttribute('role','dialog');
          const bar = document.createElement('div'); bar.className = 'ipc-starbar';
          let picked;
          for (let i=1;i<=10;i++) {
            const star = document.createElement('button'); star.ariaLabel = 'Rate '+i+' out of 10';
            star.className = 'ipc-starbar__rating__button'; star.onclick=()=>picked=i; bar.append(star);
          }
          const submit = document.createElement('button'); submit.className = 'ipc-rating-prompt__rate-button';
          submit.onclick = () => { if (!localStorage.reject) localStorage.score=picked;
            localStorage.writes = Number(localStorage.writes||0)+1; personal.textContent=picked+'/10'; dialog.remove(); };
          dialog.append(bar,submit); document.body.append(dialog);
        };
        </script>
        """;

    private const string DoubanPage = """
        <!doctype html><meta charset="utf-8"><div id="db-global-nav"><div class="top-nav-info">
        <a class="nav-user-account" href="/people/test/">我的豆瓣</a></div></div>
        <div id="info">IMDb: tt0000999</div><div id="interest_sect_level"><a href="#" id="openForm"></a></div>
        <div id="dialog"></div>
        <script>
        openForm.name = localStorage.score ? 'pbtn-10001' : 'pbtn-10001-collect';
        openForm.textContent = localStorage.score ? '修改' : '看过';
        openForm.onclick = e => {
          e.preventDefault();
          dialog.innerHTML = '<form action="/j/subject/10001/interest"><input type="radio" name="interest" value="collect" checked><input type="hidden" id="n_rating" name="rating"><textarea name="comment"></textarea><input type="submit" value="保存"></form>';
          const form = dialog.querySelector('form');
          form.rating.value=localStorage.score||''; form.comment.value=localStorage.comment||'';
          form.onsubmit = event => { event.preventDefault();
            localStorage.score=form.rating.value; localStorage.comment=form.comment.value;
            localStorage.writes=Number(localStorage.writes||0)+1; dialog.innerHTML='';
          };
        };
        </script>
        """;
}
