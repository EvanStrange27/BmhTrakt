function douban(request) {
    const reply = (state, value) => ({ state, value });
    const id = location.pathname.match(/^\/subject\/([0-9]+)\/?$/)?.[1];
    if (location.origin !== "https://movie.douban.com" || !id ||
        "https://movie.douban.com/subject/" + id + "/" !== request.target) return reply("wait");
    const group = document.querySelector("#interest_sectl .rating_self");
    const text = group?.querySelector('[property="v:average"]')?.textContent.trim();
    const score = Number(text);
    if (score >= 1 && score <= 10) return reply("rated", String(score));
    if (group && /暂无评分|评分人数不足|尚未上映/.test(group.textContent)) return reply("unrated");
    return reply("wait");
}
