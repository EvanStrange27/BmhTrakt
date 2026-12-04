function imdb(request) {
    const reply = (state, value) => ({ state, value });
    const ownOrigin = url => url.origin === "https://www.imdb.com" || url.origin === "https://imdb.com";
    if (!ownOrigin(location)) {
        if (location.origin === "https://www.amazon.com" && location.pathname.startsWith("/ap/signin"))
            return reply(request.operation === "account" ? "signedOut" : "login");
        return reply("wait");
    }
    const visible = el => el && el.getClientRects().length > 0;
    if (visible(document.querySelector('#captcha-container, #challenge-container, [name="cvf_captcha_input"]'))) return reply("challenge");
    const menu = document.querySelector('.imdb-header__account-toggle--logged-in');
    const signedIn = !!(menu || document.querySelector('[data-testid="imdbHeader-userMenuSignOut"], .imdb-header__account-menu a[href^="/registration/logout/"], [data-testid="user-ratings-shoveler-current_user"]'));
    const login = !signedIn && [...document.querySelectorAll('.imdb-header__signin-text, header a[href*="/registration/signin"], nav a[href*="/registration/signin"]')].some(visible);
    if (request.operation === "account") {
        if (signedIn) return reply("signedIn");
        if (login || (location.pathname.includes("/registration/signin") && document.body?.innerText.trim())) return reply("signedOut");
        if (document.querySelector('.imdb-header__account-toggle, [data-testid="account-menu-button"], a[href^="/registration/signout/"]')) return reply("signedIn");
        return reply("wait");
    }
    const path = location.pathname.replace(/^\/[a-z]{2}(?:-[a-z]{2})?\//i, "/");
    const titleId = url => ownOrigin(url) && url.pathname.match(/^(?:\/[a-z]{2}(?:-[a-z]{2})?)?\/title\/(tt\d+)\/?$/i)?.[1];
    const id = titleId(location);
    const target = request.target && titleId(new URL(request.target));
    const ownerOf = pathname => pathname.match(/\/user\/(ur\d+|p\.[a-z0-9_-]+)\/(?:ratings\/?)?$/i)?.[1];
    const owner = ownerOf(path);
    if (request.operation === "viewer") {
        if (!signedIn) return reply(login ? "login" : "wait");
        const link = document.querySelector('header a[href*="/user/ur"], header a[href*="/user/p."]');
        const linked = link && ownerOf(new URL(link.href).pathname);
        if (owner || linked) return reply("viewer", owner || linked);
        // The site's own "Your Ratings" shortcut redirects to the current profile. Read only its destination.
        if (!window.__bmhViewer) {
            const lookup = window.__bmhViewer = {};
            fetch("/list/ratings/", { method: "HEAD", credentials: "same-origin" }).then(r => {
                const url = new URL(r.url);
                if (r.ok && ownOrigin(url)) lookup.id = ownerOf(url.pathname);
            }).catch(() => {});
        }
        if (window.__bmhViewer.id) return reply("viewer", window.__bmhViewer.id);
        return reply("wait");
    }
    if (request.operation === "identify" && id && id === target) {
        for (const script of document.querySelectorAll('script[type="application/ld+json"]')) {
            let entry;
            try { entry = JSON.parse(script.textContent); } catch { continue; }
            if (entry["@type"] === "TVEpisode") return reply("kind", "Episode");
            if (["Movie", "ShortFilm", "TVMovie"].includes(entry["@type"])) return reply("kind", "Movie");
            if (["TVSeries", "TVSeason", "TVMiniSeries"].includes(entry["@type"])) return reply("kind", "Series");
        }
        return reply("wait");
    }
    if (login || path.includes("/registration/signin")) return reply("login");
    const ratingsPage = /^(?:\/list\/ratings|\/user\/(?:ur\d+|p\.[a-z0-9_-]+)\/ratings)\/?$/i.test(path);
    if (request.operation === "moreRatings") {
        if (!signedIn || !ratingsPage) return reply("end");
        const next = [...document.querySelectorAll('main a[rel="next"], main a[aria-label="Next page"]')].find(visible);
        if (next) {
            const url = new URL(next.href);
            if (ownOrigin(url) && url.pathname === location.pathname && url.search !== location.search) return reply("next", url.href);
        }
        const more = [...document.querySelectorAll('main button.ipc-see-more__button, main [data-testid="load-more"] button')]
            .find(e => visible(e) && !e.disabled && /^(?:\d+ more|load more(?: titles)?|show more titles|加载更多)$/i.test(e.innerText.trim()));
        const count = document.querySelectorAll('main a[href*="/title/"]').length;
        if (!more || window.__bmhRatingsCount === count) return reply("end");
        window.__bmhRatingsCount = count;
        more.click();
        return reply("more");
    }
    if (!target) return reply("wait");
    const plainScore = text => text?.trim().match(/^(10|[1-9])(?:\s*\/\s*10)?$/)?.[1];
    const yourScore = text => text?.trim().match(/^(?:your rating(?:\s+is)?|你[的给]评分|你的評分|您的评[分級]|您的評分)\s*[:：]?\s*(10|[1-9])(?:\s*\/\s*10)?$/i)?.[1];
    const panel = [...document.querySelectorAll('[data-testid="hero-rating-bar__user-rating"]')].find(visible);
    const rate = panel?.matches("button") ? panel : panel?.querySelector("button");
    const scoreAt = e => yourScore(e?.getAttribute("aria-label")) || yourScore(e?.textContent) || plainScore(e?.textContent);
    const personal = scoreAt(rate) || scoreAt(panel?.querySelector('[data-testid="hero-rating-bar__user-rating__score"]'));
    const scoreInCard = card => {
        for (const el of card.querySelectorAll('[aria-label*="rating" i], [aria-label*="评分"], [data-testid="rate-button"], .ratingGroup--user-rating, .ipc-rating-star--rate, [data-testid*="user-rating"], label, strong, span')) {
            if (!visible(el)) continue;
            const score = yourScore(el.getAttribute("aria-label")) || yourScore(el.textContent) ||
                (el.matches('[data-testid="rate-button"],.ratingGroup--user-rating,.ipc-rating-star--rate,[data-testid*="user-rating"]') && scoreAt(el));
            if (score) return score;
        }
    };
    const cardScore = () => {
        for (const link of document.querySelectorAll('a[href*="/title/' + target + '"]')) {
            if (titleId(new URL(link.href)) !== target) continue;
            const row = link.closest('article, li.ipc-metadata-list-summary-item, [data-testid="title-card"], [data-testid="episode-card"]');
            if (row) {
                // IMDb rating-list rows can link both to an episode and its parent series.
                const watched = row.querySelector('[data-testid^="inline-watched-button-tt"]')?.dataset.testid.slice("inline-watched-button-".length);
                const poster = row.querySelector('a.ipc-lockup-overlay[href*="/title/"]');
                const primary = watched || (poster && titleId(new URL(poster.href)));
                if (primary) {
                    if (primary === target) { const score = scoreInCard(row); if (score) return score; }
                    continue;
                }
            }
            for (let card = link.parentElement; card && !card.matches("main,body"); card = card.parentElement) {
                // Stop at the first shared container so a neighbouring episode's score cannot be attributed to this one.
                const ids = new Set([...card.querySelectorAll('a[href*="/title/"]')].map(a => titleId(new URL(a.href))).filter(Boolean));
                if (ids.size > 1) break;
                const score = scoreInCard(card);
                if (score) return score;
                if (card.matches('article,li.ipc-metadata-list-summary-item,[data-testid="title-card"]')) break;
            }
        }
    };
    const episodesPage = /^\/title\/tt\d+\/(?:episodes|ratings)\/?$/.test(path);
    if (request.operation === "personal" || request.operation === "list") {
        if (!signedIn) return reply("wait");
        if (request.operation === "list" ? !ratingsPage : !(id === target || episodesPage)) return reply("wait");
        const score = (id === target && personal) || cardScore();
        if (score) return reply("score", score);
        if (id === target && rate && /^(?:rate|评分|評分)$/i.test(rate.textContent.trim())) return reply("unrated");
        return reply("wait");
    }
    if (!id || id !== target) return reply("wait");
    if (request.operation === "seasonPage") {
        const link = [...document.querySelectorAll('a[href*="/episodes"]')].map(a => new URL(a.href))
            .find(url => ownOrigin(url) && /\/title\/tt\d+\/episodes\/?$/.test(url.pathname));
        return link ? reply("seasonPage", link.origin + link.pathname) : reply("wait");
    }
    const dialog = [...document.querySelectorAll('dialog[open], [role="dialog"], [aria-modal="true"], .ipc-promptable-base__panel, .ipc-rating-prompt')]
        .find(e => visible(e) && e.querySelector('.ipc-starbar, .ipc-starbar__rating__button, button[aria-label^="Rate "]'));
    const notices = () => [...document.querySelectorAll('[role="alert"], [role="status"], .ipc-toast, .ipc-snackbar, [data-testid*="toast"], [data-testid*="snackbar"]')].filter(visible);
    if (request.operation === "receipt") {
        const sent = window.__bmhImdbSubmission;
        if (sent?.target !== target || sent.stars !== request.stars) return reply("wait");
        for (const el of notices()) {
            const text = el.innerText.trim();
            if (!text || sent.before.get(el) === text) continue;
            if (/(?:failed|couldn.t|unable|failed to|error).{0,50}(?:rat(?:e|ing))|(?:评分|評分).{0,12}(?:失败|失敗)/i.test(text)) return reply("rejected");
            if (/(?:your )?rating (?:has been |was )?(?:successfully )?(?:saved|added|updated|submitted)\b|(?:评分|評分).{0,8}(?:已保存|已儲存|成功)/i.test(text)) return reply("saved");
        }
        return reply("wait");
    }
    if (!dialog) {
        if (personal && Number(personal) === request.stars) return reply("saved");
        if (request.operation === "open" && rate && rate.getAttribute("aria-disabled") !== "true") {
            rate.click();
            return reply("opening");
        }
        return reply("wait");
    }
    if (["open", "inspect"].includes(request.operation)) {
        const saved = dialog.querySelector(".ipc-rating-prompt__rating")?.textContent.trim();
        return reply(saved === String(request.stars) ? "saved" : "form");
    }
    const buttons = [...dialog.querySelectorAll('button.ipc-starbar__rating__button, .ipc-starbar button, button[aria-label^="Rate "]')];
    const valueOf = button => Number(button.getAttribute("aria-posinset") ?? button.dataset.value ??
        button.getAttribute("aria-label")?.match(/(?:^|\D)(10|[1-9])(?=\D|$)/)?.[1]);
    const star = buttons.find(button => valueOf(button) === request.stars);
    if (!star || request.stars < 1 || request.stars > 10) return reply("unsupported");
    if (request.operation === "fill") { star.click(); return reply("filled"); }
    if (request.operation === "send" || request.operation === "ready") {
        const selection = dialog.querySelector(".ipc-rating-prompt__rating")?.textContent.trim();
        if (plainScore(selection) && Number(selection) !== request.stars) return reply("wait");
        const button = dialog.querySelector('button.ipc-rating-prompt__rate-button, .ipc-rating-prompt__rate-button button, button[data-testid="rate-button"]')
            ?? [...dialog.querySelectorAll("button")].find(e => /^(Rate|评分|評分)$/i.test(e.textContent.trim()));
        if (!button || button.disabled || button.getAttribute("aria-disabled") === "true") return reply("wait");
        if (request.operation === "ready") return reply("ready");
        window.__bmhImdbSubmission = { target, stars: request.stars, before: new Map(notices().map(el => [el, el.innerText.trim()])) };
        button.click();
        return reply("sent");
    }
    return reply("wait");
}
