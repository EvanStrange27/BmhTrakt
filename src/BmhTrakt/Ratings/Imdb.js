function imdb(request) {
    const reply = (state, value) => ({ state, value });
    const official = location.origin === "https://www.imdb.com" || location.origin === "https://imdb.com";
    if (!official) {
        if (request.operation === "account" && location.protocol === "https:" &&
            location.hostname === "www.amazon.com" && location.pathname.startsWith("/ap/signin")) return reply("signedOut");
        return reply("wait");
    }
    const visible = e => e && e.getClientRects().length > 0;
    const challenge = document.querySelector('#captcha-container, #challenge-container, [name="cvf_captcha_input"]');
    if (visible(challenge)) return reply("challenge");
    const signedIn = !!document.querySelector('.imdb-header__account-toggle--logged-in, [data-testid="imdbHeader-userMenuSignOut"], ' +
        '.imdb-header__account-menu a[href^="/registration/logout/"], [data-testid="user-ratings-shoveler-current_user"]');
    const login = !signedIn && [...document.querySelectorAll('.imdb-header__signin-text, header a[href*="/registration/signin"], nav a[href*="/registration/signin"]')].some(visible);
    if (request.operation === "account") {
        if (signedIn) return reply("signedIn");
        if (login || (location.pathname.includes("/registration/signin") && document.body?.innerText.trim())) return reply("signedOut");
        if (document.querySelector('.imdb-header__account-toggle, [data-testid="account-menu-button"], a[href^="/registration/signout/"]'))
            return reply("signedIn");
        return reply("wait");
    }
    const id = location.pathname.match(/^\/(?:[a-z]{2}(?:-[a-z]{2})?\/)?title\/(tt\d+)\/?$/i)?.[1];
    if (!id || "https://www.imdb.com/title/" + id + "/" !== request.target) return reply("wait");
    if (request.operation === "identify") {
        for (const script of document.querySelectorAll('script[type="application/ld+json"]')) {
            let entry;
            try { entry = JSON.parse(script.textContent); } catch { continue; }
            if (entry["@type"] === "TVEpisode") return reply("kind", "Episode");
            if (["Movie", "ShortFilm", "TVMovie"].includes(entry["@type"])) return reply("kind", "Movie");
            if (["TVSeries", "TVSeason", "TVMiniSeries"].includes(entry["@type"])) return reply("kind", "Series");
        }
        return reply("wait");
    }
    if (login) return reply("login");
    const panel = [...document.querySelectorAll('[data-testid="hero-rating-bar__user-rating"]')].find(visible);
    const rate = panel?.matches("button") ? panel : panel?.querySelector("button");
    const dialog = [...document.querySelectorAll('dialog[open], [role="dialog"], [aria-modal="true"], .ipc-promptable-base__panel, .ipc-rating-prompt')]
        .find(e => visible(e) && e.querySelector('.ipc-starbar, .ipc-starbar__rating__button, button[aria-label^="Rate "]'));
    const scoreText = rate?.querySelector('[data-testid="hero-rating-bar__user-rating__score"]')?.textContent ?? rate?.textContent;
    const personal = scoreText?.trim().match(/^(10|[1-9])(?:\s*\/\s*10)?$/)?.[1];
    if (request.operation === "settle") return reply(dialog ? "wait" : "closed");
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
    if (request.operation === "fill") {
        star.click();
        return reply("filled");
    }
    if (request.operation === "send") {
        const selection = dialog.querySelector(".ipc-rating-prompt__rating")?.textContent.trim();
        if (/^(10|[1-9])$/.test(selection) && Number(selection) !== request.stars) return reply("wait");
        const button = dialog.querySelector('button.ipc-rating-prompt__rate-button, .ipc-rating-prompt__rate-button button, button[data-testid="rate-button"]')
            ?? [...dialog.querySelectorAll("button")].find(e => /^(Rate|评分|評分)$/i.test(e.textContent.trim()));
        if (!button || button.disabled || button.getAttribute("aria-disabled") === "true") return reply("wait");
        button.click();
        return reply("sent");
    }
    return reply("wait");
}
