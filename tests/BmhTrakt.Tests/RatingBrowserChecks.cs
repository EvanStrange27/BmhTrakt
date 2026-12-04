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
        int imdbTitleLoads = 0;
        int ratingPosts = 0;
        foreach (var web in new[] { imdb, douban })
        {
            await web.StartAsync(stop);
            web.Core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            web.Core.WebResourceRequested += (_, args) =>
            {
                var url = new Uri(args.Request.Uri);
                if (url.GetLeftPart(UriPartial.Path) == Imdb) imdbTitleLoads++;
                if (url.Host == "www.imdb.com" && url.AbsolutePath == "/graphql")
                {
                    ratingPosts++;
                    const string vote = """{"data":{"rateTitle":{"title":{"id":"tt0000999","userRating":{"value":6}}}}}""";
                    args.Response = web.Core.Environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(vote)),
                        200, "OK", "Content-Type: application/json\r\nCache-Control: no-store");
                    return;
                }
                var body = url.Host switch
                {
                    "search.douban.com" => """<div class="item-root"><a class="title-text" href="https://movie.douban.com/subject/10001/">Film</a></div>""",
                    "movie.douban.com" => DoubanPage,
                    "www.imdb.com" when url.AbsolutePath == "/registration/accountsettings/" =>
                        """<nav><label class="imdb-header__account-toggle--logged-in">Account</label><a hidden data-testid="imdbHeader-userMenuSignOut" href="/registration/logout/">Sign out</a></nav>""",
                    "www.imdb.com" when url.AbsolutePath == "/registration/signin/" =>
                        """<nav><a class="imdb-header__signin-text" href="/registration/signin/">Sign in</a></nav>""",
                    "www.imdb.com" when url.AbsolutePath == "/user/ur0000999/" => "<main><h1>Public profile</h1></main>",
                    "www.imdb.com" when url.AbsolutePath == "/list/ratings/" || url.AbsolutePath == "/title/tt0000010/episodes/" => ImdbCards,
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
        var result = await WebRatings.PublishAsync(imdb, RatingSite.Imdb, Imdb, 9, comment, () => { }, stop);
        check(result.State == "saved" && imdbTitleLoads == 1, "an explicit IMDb save notice completes without reloading the title");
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
        var rejected = await WebRatings.PublishAsync(imdb, RatingSite.Imdb, Imdb, 7, "", () => { }, stop);
        check(rejected.State == "rejected" && await Read(imdb, "score") == "10", "an optimistic update rejected by the server is never acknowledged");
        await imdb.Core.ExecuteScriptAsync("localStorage.removeItem('reject'); localStorage.setItem('silent','1')");
        var pending = await WebRatings.PublishAsync(imdb, RatingSite.Imdb, Imdb, 8, "", () => { }, stop);
        check(pending.State == "pending", "a click and an optimistic score alone cannot confirm an IMDb rating");
        var checkDraft = new Draft(movie, Stars: 8, ImdbCheck: new(Imdb, "ur0000999", DateTimeOffset.UtcNow, Guid.NewGuid()));
        var writes = await Read(imdb, "writes");
        var confirmed = await WebRatings.VerifyImdbAsync(imdb, checkDraft, false, stop);
        check(confirmed == new PageReply("score", "8") && await Read(imdb, "writes") == writes, "the later check reads the personal score without voting again");
        await imdb.Core.ExecuteScriptAsync("localStorage.setItem('network','1')");
        using var editor = CancellationTokenSource.CreateLinkedTokenSource(stop);
        string? submitter = null;
        var loadsBeforeVote = imdbTitleLoads;
        var network = await WebRatings.PublishAsync(imdb, RatingSite.Imdb, Imdb, 6, "", () => { }, editor.Token,
            viewer => { submitter = viewer; editor.Cancel(); }, receiptLifetime: stop);
        check(network.State == "saved" && submitter == "ur0000999" && imdbTitleLoads == loadsBeforeVote + 1,
            $"the website's response confirms the exact vote after the editor closes (result {network.State}, viewer matched {submitter == "ur0000999"}, loads {imdbTitleLoads - loadsBeforeVote}, requests {ratingPosts})");
        var wrongViewer = checkDraft with { ImdbCheck = checkDraft.ImdbCheck! with { Viewer = "ur7777777" } };
        check((await WebRatings.VerifyImdbAsync(imdb, wrongViewer, false, stop)).State == "viewer", "a different IMDb account cannot confirm the vote");
        foreach (var (url, operation) in new[] { ("https://www.imdb.com/list/ratings/", "list"), ("https://www.imdb.com/title/tt0000010/episodes/", "personal") })
        {
            await imdb.VisitAsync(url, stop);
            check(await imdb.ReadAsync(operation, stop, Imdb) == new PageReply("score", "8"), "the exact episode card supplies its personal rating");
            check((await imdb.ReadAsync(operation, stop, "https://www.imdb.com/title/tt0000002/")).State == "wait",
                "a neighbour's personal rating and a matching public average do not qualify");
        }
        var request = JsonDocument.Parse("""{"operationName":"RateTitle","variables":{"input":{"titleId":"tt0000999","rating":8}}}""").RootElement;
        var accepted = JsonDocument.Parse("""{"data":{"rateTitle":{"rating":{"value":8}}}}""").RootElement;
        check(ImdbReceipt.Interpret(request, accepted, "tt0000999", 8, 200)?.State == "saved" &&
            ImdbReceipt.Interpret(request, accepted, "tt0000888", 8, 200) is null, "a rating response is bound to the exact submitted title and score");
        var error = JsonDocument.Parse("""{"errors":[{"message":"Voting was rejected"}]}""").RootElement;
        check(ImdbReceipt.Interpret(request, error, "tt0000999", 8, 200)?.State == "rejected" &&
            ImdbReceipt.Interpret(request, accepted, "tt0000999", 8, 503) is null, "a bare HTTP success or failed transport cannot certify the vote");
    }

    private const string ImdbPage = """
        <!doctype html><meta charset="utf-8"><header><button class="imdb-header__account-toggle--logged-in">Profile</button><a href="/user/ur0000999/">Your profile</a></header>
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
            localStorage.writes = Number(localStorage.writes||0)+1; personal.textContent=picked+'/10'; dialog.remove();
            if (localStorage.network) fetch('/graphql', {method:'POST',headers:{'Content-Type':'application/json'},
              body:JSON.stringify({operationName:'RateTitle',variables:{input:{titleId:'tt0000999',rating:Number(picked)}}})})
              .then(response=>response.json()).then(data=>{ localStorage.score=data.data.rateTitle.title.userRating.value; });
            if (!localStorage.silent) { const notice=document.createElement('div'); notice.setAttribute('role','status');
              notice.textContent=localStorage.reject ? 'Unable to save rating' : 'Your rating has been saved'; document.body.append(notice); } };
          dialog.append(bar,submit); document.body.append(dialog);
        };
        </script>
        """;

    private const string ImdbCards = """
        <!doctype html><header><button class="imdb-header__account-toggle--logged-in">Profile</button><a href="/user/ur0000999/">Your profile</a></header>
        <main><article><a href="/title/tt0000001/">First episode</a><span>Your rating: 10</span></article>
        <article><a href="/title/tt0000002/">Second episode</a><span class="ipc-rating-star--imdb">8</span></article>
        <article><a href="/title/tt0000999/">Target episode</a><span>Your rating: 8</span></article></main>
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
