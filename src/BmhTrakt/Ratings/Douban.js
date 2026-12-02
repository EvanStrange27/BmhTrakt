function douban(request) {
    const reply = (state, value) => ({ state, value });
    const visible = e => e && e.getClientRects().length > 0;
    const host = location.hostname;
    if (location.protocol !== "https:" || location.port) return reply("wait");
    if (host === "sec.douban.com") return reply("challenge");
    if (host === "accounts.douban.com") return reply("signedOut");
    if (!["movie.douban.com", "www.douban.com", "search.douban.com"].includes(host)) return reply("wait");
    const nav = document.querySelector("#db-global-nav .top-nav-info");
    const loggedOut = nav?.querySelector(".nav-login, a[href*='passport/login']");
    if (request.operation === "account") {
        if (loggedOut) return reply("signedOut");
        if (nav?.querySelector(".nav-user-account, a[href*='/people/'], a[href*='logout']") ||
            (host === "www.douban.com" && /^\/people\/[^/]+\/?$/.test(location.pathname) && nav)) return reply("signedIn");
        return reply("wait");
    }
    if (request.operation === "search") {
        if (host !== "search.douban.com") return reply("wait");
        const links = [...new Set([...document.querySelectorAll('.item-root a.title-text[href]')].map(e => e.href))];
        if (links.length) return links.length === 1 ? reply("candidate", links[0]) : reply("ambiguous");
        return reply(document.querySelector(".no-result") ? "ambiguous" : "wait");
    }
    const id = location.pathname.match(/^\/subject\/([0-9]+)\/?$/)?.[1];
    if (host !== "movie.douban.com" || !id || "https://movie.douban.com/subject/" + id + "/" !== request.target)
        return reply("wait");
    const info = document.querySelector("#info");
    if (request.operation === "identify") {
        if (!info) return reply("wait");
        const imdb = info.textContent.match(/\bIMDb\s*[:：]\s*(tt[0-9]+)\b/i)?.[1];
        if (request.expectedImdb) return reply(imdb === request.expectedImdb ? "exact" : "ambiguous");
        return reply("kind", /(?:集数|单集片长|首播)\s*[:：]/.test(info.textContent) ? "Season" : "Movie");
    }
    if (loggedOut) return reply("login");
    const interest = document.querySelector("#interest_sect_level");
    const form = [...document.querySelectorAll('#dialog form, [id^="collect_form_"] form, form[action*="/interest"]')]
        .find(f => visible(f) && f.querySelector('[name="rating"], #n_rating') &&
            new URL(f.action, location.href).hostname === host &&
            new URL(f.action, location.href).pathname.split("/").includes(id));
    if (request.operation === "settle") {
        if (form?.querySelector("#error")?.textContent.trim()) return reply("rejected");
        return reply(form ? "wait" : "closed");
    }
    const links = [...new Set([...(interest?.querySelectorAll("a") ?? []),
        ...document.querySelectorAll('a[name="pbtn-' + id + '"], a[name^="pbtn-' + id + '-"]')])];
    const edit = links.find(a => /^(修改|编辑)(?:评价|评分|短评|评价和标签)?$/.test(a.textContent.trim()));
    const wasWatched = /我看过|已看过/.test(interest?.textContent ?? "");
    const ownStars = interest?.querySelector('[class*="rating"][class*="-t"]')?.className.match(/\brating([1-5])-t\b/)?.[1];
    if (!form) {
        if (wasWatched && Number(ownStars) === request.stars && !request.comment) return reply("saved");
        if (request.operation === "open") {
            const open = edit ?? links.find(a => a.name === "pbtn-" + id + "-collect" || a.textContent.trim() === "看过");
            if (open?.classList.contains("a_show_login")) return reply("login");
            if (open) { open.click(); return reply("opening"); }
        }
        return reply("wait");
    }
    const watched = form.querySelector('input[name="interest"][value="collect"]');
    const selectedRating = () => form.querySelector('[name="rating"]:not([type="radio"]), #n_rating') ??
        form.querySelector('[name="rating"]:checked');
    const rating = selectedRating() ?? form.querySelector('input[type="radio"][name="rating"]');
    const text = form.querySelector('textarea[name="comment"], textarea#comment');
    const normalize = s => s.replace(/\r\n?/g, "\n").trim();
    const matches = () => Number(selectedRating()?.value) === request.stars && (watched?.checked ||
        form.querySelector('input[type="hidden"][name="interest"]')?.value === "collect") &&
        (!request.comment || (text && normalize(text.value) === normalize(request.comment)));
    if (["open", "inspect"].includes(request.operation)) {
        // Only an edit of an existing collection can establish that it is already saved.
        return reply((edit || wasWatched) && matches() ? "saved" : "form");
    }
    if (!rating || (request.comment && !text) || !Number.isInteger(request.stars) ||
        request.stars < 1 || request.stars > 5) return reply("unsupported");
    if (request.operation === "fill") {
        if (watched?.type === "radio" && !watched.checked) watched.click();
        const star = form.querySelector('#star' + request.stars + ', [name="rating"][type="radio"][value="' + request.stars + '"]');
        if (star) star.click();
        if (rating.type !== "radio") {
            rating.value = String(request.stars);
            rating.dispatchEvent(new Event("change", { bubbles: true }));
        }
        if (request.comment && text) {
            text.value = request.comment;
            text.dispatchEvent(new Event("input", { bubbles: true }));
            text.dispatchEvent(new Event("change", { bubbles: true }));
        }
        // Publishing a movie rating does not opt the user into extra social shares.
        for (const share of form.querySelectorAll('input[type="checkbox"][name^="share-"]:checked, .shuo input[type="checkbox"]:checked'))
            share.click();
        return reply("filled");
    }
    if (request.operation === "send") {
        if (!matches()) return reply("unsupported");
        const button = form.querySelector('input[type="submit"], button[type="submit"], #submits .bn-flat input');
        if (!button || button.disabled) return reply("wait");
        button.click();
        return reply("sent");
    }
    return reply("wait");
}
