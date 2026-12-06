function imdb(request) {
    const reply = (state, value) => ({ state, value });
    if (location.origin !== "https://www.imdb.com" && location.origin !== "https://imdb.com") return reply("wait");
    const visible = e => e && e.getClientRects().length > 0;
    const ratingValue = value => {
        const text = String(value ?? "").trim();
        if (!/^(?:10|[1-9])(?:[.,]\d+)?$/.test(text)) return null;
        const score = Number(text.replace(",", "."));
        return score >= 1 && score <= 10 ? score : null;
    };
    if (request.operation === "seasonAudience" || request.operation === "seasonMore") {
        const target = new URL(request.target);
        const season = target.searchParams.get("season");
        const path = location.pathname.match(/^\/(?:[a-z]{2}(?:-[a-z]{2})?\/)?(title\/tt\d+\/episodes)\/?$/i)?.[1];
        if ("/" + path + "/" !== target.pathname || !/^\d+$/.test(season ?? "") ||
            new URL(location.href).searchParams.get("season") !== season) return reply("wait");
        const list = document.querySelector('[data-testid="episodes-page-container"]') ?? document.querySelector("main");
        if (!list) return reply("wait");
        const cards = [...list.querySelectorAll('.episode-item-wrapper, [data-testid="episode-item-wrapper"]')];
        const episodes = new Map();
        for (const card of cards) {
            const link = card.querySelector('a[data-testid="episode-item-title"], a.ipc-title-link-wrapper, a[href^="/title/tt"]');
            const episode = link?.getAttribute("href")?.match(/\/title\/(tt\d+)(?:[/?#]|$)/)?.[1];
            if (!episode || target.pathname.includes("/" + episode + "/")) continue;
            const element = card.querySelector('.ipc-rating-star--imdb .ipc-rating-star--rating, [data-testid="ratingGroup--imdb-rating"] .ipc-rating-star--rating');
            const score = ratingValue(element?.textContent);
            if (element && score === null) return reply("wait");
            if (score !== null || !episodes.has(episode)) episodes.set(episode, score);
        }
        const more = [...list.querySelectorAll('button[data-testid="load-more-episodes"], .episode-list button.ipc-see-more__button, button.ipc-see-more__button')].find(visible);
        if (request.operation === "seasonMore") {
            if (!more || more.disabled || episodes.size !== request.previousCount) return reply("wait");
            more.click();
            return reply("advanced");
        }
        if (episodes.size <= request.previousCount) return reply("wait");
        if (more) return more.disabled ? reply("wait") : { state: "more", count: episodes.size };
        const scores = [...episodes.values()].filter(score => score !== null);
        if (!scores.length) return { state: "unrated", count: 0 };
        // The list publishes one decimal place. Sum tenths and round the mean once.
        const sum = scores.reduce((total, score) => total + Math.round(score * 10), 0);
        const rounded = Math.floor((sum * 2 + scores.length) / (2 * scores.length)) / 10;
        return { state: "rated", value: String(rounded), count: scores.length };
    }
    const id = location.pathname.match(/^\/(?:[a-z]{2}(?:-[a-z]{2})?\/)?title\/(tt\d+)\/?$/i)?.[1];
    if (!id || "https://www.imdb.com/title/" + id + "/" !== request.target) return reply("wait");
    for (const script of document.querySelectorAll('script[type="application/ld+json"]')) {
        let entry;
        try { entry = JSON.parse(script.textContent); } catch { continue; }
        if (!entry || typeof entry !== "object") continue;
        if (entry["@type"] !== "TVEpisode") continue;
        if (typeof entry.url === "string" && entry.url.match(/\/title\/(tt\d+)(?:[/?#]|$)/)?.[1] !== id) continue;
        const aggregate = entry.aggregateRating;
        if (!aggregate || Number(aggregate.ratingCount) === 0) return reply("unrated");
        const score = ratingValue(aggregate.ratingValue);
        return score === null ? reply("wait") : reply("rated", String(score));
    }
    return reply("wait");
}
