import {createHash} from 'node:crypto';
import {createRequire} from 'node:module';
import {createInterface} from 'node:readline';
import {pathToFileURL} from 'node:url';
import path from 'node:path';

// Run in the installed douban-cli environment. Session management, paging, safe
// record edits and their read-back verification all belong to that package.
const entry = pathToFileURL(path.join(process.argv[2], 'index.js'));
const {ensureAuth} = await import(new URL('auth.js', entry));
const {loadAuthenticatedUserCollectionPage} = await import(new URL('api/collection.js', entry));
const {editPersonalRecord, getPersonalRecord} = await import(new URL('api/record.js', entry));
const {fetchHtml, BASE} = await import(new URL('api/common.js', entry));
const {searchMovies} = await import(new URL('api/search.js', entry));
const {load} = createRequire(entry)('cheerio');
const requireValue = (ok, code = 'schema') => {
    if (!ok) throw Object.assign(new Error(), {watchError: code});
};

function summary(item) {
    requireValue(/^[1-9][0-9]{0,11}$/.test(item.id) && item.title);
    const date = item.date && /^\d{4}-\d\d-\d\d$/.test(item.date) ? item.date + 'T12:00:00+08:00' : null;
    return {id: String(item.id), title: item.title, kind: 'entry', watched: true, at: date,
        rating: item.rating || null};
}

async function detail(auth, id) {
    const url = BASE + '/subject/' + id + '/';
    const html = await fetchHtml(url, {Referer: BASE + '/', Cookie: auth.cookies});
    const $ = load(html);
    const title = $('span[property="v:itemreviewed"]').first().text().trim();
    const info = $('#info').text();
    const canonical = $('link[rel="canonical"]').attr('href');
    requireValue(title && info && (!canonical || canonical === url), 'missing');
    const imdb = info.match(/IMDb\s*[:：]\s*(tt[0-9]{5,12})\b/i)?.[1];
    const episodes = Number(info.match(/集数\s*[:：]\s*([0-9]+)/)?.[1]) || null;
    const isSeries = episodes || /单集片长|集数\s*[:：]/.test(info) || $('.episode_list, #season').length ||
        /(?:tv_show|video.tv_show|series)/i.test($('meta[property="og:type"]').attr('content') ?? '');
    return {id, title, kind: isSeries ? 'series' : 'movie', other: imdb || null,
        year: Number($('.year').first().text().match(/[0-9]{4}/)?.[0]) || null, count: episodes};
}

let session;
let verifiedQueue = false;
async function handle(req) {
    // A manual queue pins the authenticated session returned by its explicit
    // identity check. A scan and its subsequent writes still re-check login.
    if (req.op === 'history') verifiedQueue = false;
    if (!session || req.op === 'identity' || (req.op === 'write' && !verifiedQueue))
        session = await ensureAuth();
    const auth = session;
    requireValue(auth.accountId, 'login');
    const owner = createHash('sha256').update(String(auth.accountId)).digest('hex');
    if (req.op === 'identity') {
        verifiedQueue = true;
        return {owner};
    }
    const initial = req.op === 'history' && req.cursor == null && req.owner == null;
    requireValue(initial || req.owner === owner, 'account');
    if (req.op === 'history') {
        const start = Number(req.cursor ?? 0);
        requireValue(Number.isSafeInteger(start) && start >= 0);
        const page = await loadAuthenticatedUserCollectionPage({kind:'movie', status:'collect',
            userId: auth.accountId, start, count: 15, pageDelayMs: 1000}, auth.cookies);
        requireValue(!page.partial && (page.total !== undefined || !page.items.length), 'partial');
        return {owner, total: page.total ?? 0, items: page.items.map(summary),
            cursor: page.nextStart === null ? null : String(page.nextStart)};
    }
    if (req.op === 'search') {
        requireValue(/^tt[0-9]{5,12}$/.test(req.imdb));
        const hits = await searchMovies(req.imdb, 0, 5);
        if (hits.length !== 1 || !/^[0-9]+$/.test(hits[0].id)) return null;
        const candidate = await detail(auth, String(hits[0].id));
        return candidate.other === req.imdb ? candidate : null;
    }
    const id = req.id;
    requireValue(/^[1-9][0-9]{0,11}$/.test(id));
    if (req.op === 'detail') return detail(auth, id);
    requireValue(req.op === 'read' || req.op === 'write');
    if (req.op === 'write') {
        const subject = await detail(auth, id);
        requireValue(subject.kind === req.kind && ['movie', 'series'].includes(req.kind) &&
            (!req.expected || subject.other === req.expected) &&
            (req.kind !== 'series' || subject.count === req.count ||
                (!req.expected && subject.count === null)), 'mapping');
    }
    const before = await getPersonalRecord('movie', id, auth.cookies);
    requireValue(before.id === id && ['none','wish','do','collect'].includes(before.status));
    requireValue(typeof before.private === 'boolean' && (before.rating === null ||
        Number.isInteger(before.rating) && before.rating >= 1 && before.rating <= 5));
    const status = rec => ({id, watched: rec.status === 'collect', rating: rec.rating, private: rec.private});
    if (req.op === 'read') return status(before);
    requireValue(req.owner === owner && typeof req.private === 'boolean', 'account');
    requireValue(req.add === true || before.status === 'collect', 'verify');
    const patch = {};
    if (before.status !== 'collect') patch.status = 'collect';
    if (before.status === 'none' && req.private) patch.private = true;
    if (req.rating != null && before.rating == null) {
        requireValue(Number.isInteger(req.rating) && req.rating >= 1 && req.rating <= 5);
        patch.rating = req.rating;
    }
    if (!Object.keys(patch).length) return status(before);
    const result = await editPersonalRecord('movie', id, patch, auth.cookies, false);
    requireValue(result.verified && !result.dryRun && result.after.id === id &&
        result.after.status === 'collect' && (!patch.private || result.after.private) &&
        (patch.rating == null || result.after.rating === patch.rating), 'verify');
    return status(result.after);
}

function failure(error) {
    if (error.watchError) return error.watchError;
    // ensureAuth can wrap a transport/challenge error in a login message.
    // Classify its underlying cause first and never output URLs or messages.
    const cause = error.code || error.status ? error : error.cause ?? error;
    const reason = String(cause.message);
    const status = cause.status ?? Number(reason.match(/\bHTTP\s+(\d{3})\b/i)?.[1]);
    if (cause.code === 'CHALLENGE' || status === 429 || status === 403 ||
        /频繁|访问受限|验证码|访问验证|挑战|anti-bot|challenge|captcha|too many requests/i.test(reason))
        return 'limit';
    if (cause.code === 'AUTH_REQUIRED' || status === 401)
        return 'login';
    if (status === 404 || /条目不存在|条目已被移除/.test(reason)) return 'missing';
    if (['SCHEMA_MISMATCH', 'CONTENT_TYPE', 'INVALID_JSON'].includes(cause.code)) return 'schema';
    if (cause.code === 'NETWORK' ||
        [408, 500, 502, 503, 504].includes(status) ||
        /fetch failed|network|time.?out|timed out|超时|ECONN|ENOTFOUND|EAI_AGAIN/i.test(reason + ' ' + cause.code))
        return 'network';
    if (/登录|账号|authentication is required/i.test(reason)) return 'login';
    if (/未确认|提交|核对/.test(reason)) return 'verify';
    return 'schema';
}

const lines = createInterface({input: process.stdin, crlfDelay: Infinity});
for await (const line of lines) {
    try {
        process.stdout.write(JSON.stringify({data: await handle(JSON.parse(line))}) + '\n');
    } catch (error) {
        const code = failure(error);
        if (code === 'login' || code === 'account') {
            session = undefined;
            verifiedQueue = false;
        }
        process.stdout.write(JSON.stringify({error: code}) + '\n');
    }
}
