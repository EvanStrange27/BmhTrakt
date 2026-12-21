"""Small JSON-lines adapter for the installed imdb-personal-mcp environment."""
import datetime
import hashlib
import json
import re
import sys

from imdb_personal.api import ImdbApi, ImdbError
from imdb_personal.config import load_config

OWNER = "user { profile { userId } }"
DETAILS = """
  id titleType { id } titleText { text } originalTitleText { text } releaseYear { year }
  userRating { value }
  series {
    series { id titleText { text } }
    displayableEpisodeNumber { displayableSeason { season } episodeNumber { episodeNumber } }
  }
"""
HISTORY = """query WatchHistory($after: ID, $first: Int!) {
  %s
  userWatchedTitles(first: $first, after: $after) {
    total pageInfo { hasNextPage endCursor }
    edges { node { watchedStatus { isWatched firstWatched } title { %s } } }
  }
}""" % (OWNER, DETAILS)
TITLE = """query WatchTitle($id: ID!) {
  %s
  title(id: $id) { %s userWatchedStatus { isWatched firstWatched } }
}""" % (OWNER, DETAILS)
# A queue already has the title metadata. Read the identity, mapping and
# personal state together on both sides of a write, without loading history.
STATE_FIELDS = """
  id titleType { id } userRating { value } userWatchedStatus { isWatched }
  series {
    series { id }
    displayableEpisodeNumber { displayableSeason { season } episodeNumber { episodeNumber } }
  }
"""
STATE = "query WatchTitle($id: ID!) { %s title(id: $id) { %s } }" % (OWNER, STATE_FIELDS)
MARK = """mutation MarkTitle($id: ID!) {
  addWatchedTitle(titleId: $id) { success }
}"""
EPISODES = """query SeriesEpisodes($id: ID!, $after: ID) {
  %s
  title(id: $id) {
    id titleType { id }
    episodes {
      episodes(first: 100, after: $after) {
        total pageInfo { hasNextPage endCursor }
        edges { node {
          id titleType { id } releaseDate { year month day }
          series {
            series { id }
            displayableEpisodeNumber { displayableSeason { season } episodeNumber { episodeNumber } }
          }
        } }
      }
    }
  }
}""" % OWNER


def check(ok, code='schema'):
    if not ok:
        raise ValueError(code)


def identity(data, req):
    user = ((data.get('user') or {}).get('profile') or {}).get('userId')
    check(user, 'login')
    owner = hashlib.sha256(user.encode('utf8')).hexdigest()
    initial = req['op'] == 'identity' or (
        req['op'] == 'history' and req.get('cursor') is None and req.get('owner') is None)
    check(initial or req.get('owner') == owner, 'account')
    return owner


def number(n):
    return int(n) if n is not None and re.fullmatch('[0-9]{1,5}', str(n)) else None


def item(t, watched, *, state_only=False):
    check(t and re.fullmatch(r'tt[0-9]{5,12}', t['id']), 'missing')
    kind = t['titleType']['id']
    if kind in ('movie', 'short', 'tvMovie', 'tvShort', 'video', 'tvSpecial'):
        kind = 'movie'
    elif kind == 'tvEpisode':
        kind = 'episode'
    elif kind in ('tvSeries', 'tvMiniSeries'):
        kind = 'series'
    else:
        kind = 'other'
    series = t.get('series') or {}
    parent = series.get('series') or {}
    pos = series.get('displayableEpisodeNumber') or {}
    check(isinstance(watched.get('isWatched'), bool))
    rating = t['userRating']
    value = None if rating is None else rating['value']
    check(value is None or type(value) is int and 1 <= value <= 10)
    return dict(id=t['id'], title=None if state_only else t['titleText']['text'], kind=kind,
                original=(t.get('originalTitleText') or {}).get('text'),
                year=(t.get('releaseYear') or {}).get('year'),
                rating=value,
                watched=watched['isWatched'], at=watched.get('firstWatched'),
                parent=parent.get('id'), show=(parent.get('titleText') or {}).get('text'),
                season=number((pos.get('displayableSeason') or {}).get('season')),
                episode=number((pos.get('episodeNumber') or {}).get('episodeNumber')))


def title_state(t, req):
    check(t and t['id'] == req['id'], 'missing')
    state = item(t, t['userWatchedStatus'], state_only=req['op'] == 'write')
    if req['op'] == 'write':
        check(req.get('kind') in ('movie', 'episode') and state['kind'] == req['kind'], 'mapping')
        if req.get('parent'):
            check(state['parent'] == req['parent'] and state['season'] == req.get('season') and
                  state['episode'] == req.get('episode'), 'mapping')
    return state


def read(api, req):
    data = api._graphql(STATE if req['op'] == 'write' else TITLE, {'id': req['id']}, 'WatchTitle')
    identity(data, req)
    return title_state(data.get('title'), req)


def failure(error):
    # The MCP wraps transport errors and several distinct GraphQL responses.
    # Only transient errors may restart the read-before-write transaction.
    code = error.code
    message = str(error)
    status = re.search(r'\bHTTP (\d{3})\b', message)
    status = int(status[1]) if status else None
    if code == 'AUTH_REQUIRED' or status == 401:
        return 'login'
    if code in ('ANTI_BOT', 'RATE_LIMITED') or status in (403, 429) or re.search(
            r'\brate.limit|throttl|too many requests|captcha', message, re.I):
        return 'limit'
    if status in (408, 500, 502, 503, 504) or (code == 'HTTP_ERROR' and status is None):
        return 'network'
    if code == 'BAD_RESPONSE':
        if re.search(r'title (?:was )?not found|invalid title id', message, re.I):
            return 'missing'
        if re.search(r'timed? out|temporarily unavailable|internal server error', message, re.I):
            return 'network'
        if 'did not confirm the new rating' in message:
            return 'verify'
    return 'schema'


def grouped(api, req, titles, *, mark=False):
    # Only the alias indices are interpolated. Title IDs remain variables.
    args = {f'id{i}': t['id'] for i, t in enumerate(titles)}
    params = ', '.join(f'${name}: ID!' for name in args)
    if mark:
        fields = ' '.join(f't{i}: addWatchedTitle(titleId: ${name}) {{ success }}'
                          for i, name in enumerate(args))
        api._graphql(f'mutation MarkBatch({params}) {{ {fields} }}', args, 'MarkBatch')
        return
    fields = ' '.join(f't{i}: title(id: ${name}) {{ {STATE_FIELDS} }}'
                      for i, name in enumerate(args))
    data = api._graphql(f'query WatchBatch({params}) {{ {OWNER} {fields} }}', args, 'WatchBatch')
    identity(data, req)
    return {t['id']: title_state(data.get(f't{i}'), t) for i, t in enumerate(titles)}


def watches(api, req):
    titles = req['items']
    check(isinstance(titles, list) and 1 <= len(titles) <= 10, 'batch')
    for t in titles:
        check(t.get('owner') and t['owner'] == req.get('owner'), 'account')
        check(t.get('op') == 'write' and t.get('add') is True and t.get('rating') is None and
              re.fullmatch(r'tt[0-9]{5,12}', t['id']), 'batch')
    check(len({t['id'] for t in titles}) == len(titles), 'batch')
    try:
        states = grouped(api, req, titles)
        missing = [t for t in titles if not states[t['id']]['watched']]
        if missing:
            grouped(api, req, missing, mark=True)
            states.update(grouped(api, req, missing))
        check(all(s['watched'] for s in states.values()), 'batch_item')
        return [dict(id=s['id'], watched=True, rating=s['rating']) for s in states.values()]
    except ImdbError as ex:
        if failure(ex) in ('network', 'login', 'limit'):
            raise
        if failure(ex) in ('missing', 'verify'):
            raise ValueError('batch_item') from ex
    except ValueError as ex:
        if str(ex) in ('account', 'login'):
            raise
        if str(ex) in ('batch_item', 'mapping', 'missing', 'verify'):
            raise ValueError('batch_item') from ex
    except (KeyError, TypeError, AttributeError):
        pass
    # Unsupported aliases, missing titles and partial acknowledgements need
    # individual preflights. Never assume that the whole mutation failed.
    raise ValueError('batch')


def episodes(api, req):
    parent = req['id']
    check(re.fullmatch(r'tt[0-9]{5,12}', parent))
    data = api._graphql(EPISODES, {'id': parent, 'after': req.get('cursor')}, 'SeriesEpisodes')
    owner = identity(data, req)
    title = data.get('title')
    check(title and title['id'] == parent and
          title['titleType']['id'] in ('tvSeries', 'tvMiniSeries'), 'mapping')
    page = (title.get('episodes') or {}).get('episodes')
    check(page and 'total' in page, 'missing')
    result = []
    for edge in page['edges']:
        node = edge.get('node') or {}
        series = node.get('series') or {}
        check((series.get('series') or {}).get('id') == parent and
              (node.get('titleType') or {}).get('id') == 'tvEpisode', 'mapping')
        pos = series.get('displayableEpisodeNumber') or {}
        release = node.get('releaseDate') or {}
        try:
            date = datetime.date(release['year'], release['month'], release['day']).isoformat()
        except (TypeError, ValueError, KeyError):
            date = None
        result.append(dict(id=node['id'], date=date,
                           season=number((pos.get('displayableSeason') or {}).get('season')),
                           episode=number((pos.get('episodeNumber') or {}).get('episodeNumber'))))
    paging = page['pageInfo']
    check(isinstance(paging['hasNextPage'], bool) and
          (not paging['hasNextPage'] or paging['endCursor']), 'mapping')
    return dict(owner=owner, parent=parent, total=page['total'], items=result,
                cursor=paging['endCursor'] if paging['hasNextPage'] else None)


def handle(api, req):
    if req['op'] == 'watches':
        return watches(api, req)
    if req['op'] == 'identity':
        data = api._graphql('query WatchIdentity { %s }' % OWNER, {}, 'WatchIdentity')
        return {'owner': identity(data, req)}
    if req['op'] == 'episodes':
        return episodes(api, req)
    if req['op'] == 'history':
        data = api._graphql(HISTORY, {'first': req['limit'], 'after': req.get('cursor')}, 'WatchHistory')
        owner = identity(data, req)
        page = data['userWatchedTitles']
        result = []
        for edge in page['edges']:
            node = edge['node']
            entry = item(node['title'], node['watchedStatus'])
            check(entry['watched'])
            result.append(entry)
        paging = page['pageInfo']
        check(isinstance(paging['hasNextPage'], bool) and
              (not paging['hasNextPage'] or paging['endCursor']))
        return dict(owner=owner, total=page['total'], items=result,
                    cursor=paging['endCursor'] if paging['hasNextPage'] else None)

    check(req['op'] in ('read', 'write') and re.fullmatch(r'tt[0-9]{5,12}', req['id']))
    before = read(api, req)
    if req['op'] == 'read':
        return before
    check(req.get('add') is True or before['watched'], 'verify')
    score = req.get('rating')
    check(score is None or type(score) is int and 1 <= score <= 10)
    if before['watched'] and (score is None or before['rating'] is not None):
        return before
    # IMDb counts a rating as a watch. Never manufacture a score to mark a title.
    try:
        if score is not None and before['rating'] is None:
            api.set_my_rating(req['id'], score)
        elif not before['watched']:
            api._graphql(MARK, {'id': req['id']}, 'MarkTitle')
    except ImdbError as ex:
        if failure(ex) != 'verify':
            raise
    # A missing acknowledgement alone doesn't establish success or failure.
    # A second mutation is never issued on the strength of that response.
    after = read(api, req)
    check(after['watched'] and (score is None or after['rating'] is not None), 'verify')
    return after


if __name__ == '__main__':
    client = ImdbApi(load_config())
    sys.stdin.reconfigure(encoding='utf-8')
    for line in sys.stdin:
        try:
            res = {'data': handle(client, json.loads(line))}
        except ImdbError as ex:
            res = {'error': failure(ex)}
        except ValueError as ex:
            res = {'error': str(ex) if str(ex) in ('login', 'account', 'missing', 'verify', 'mapping', 'batch', 'batch_item') else 'schema'}
        except Exception:
            res = {'error': 'schema'}
        print(json.dumps(res, ensure_ascii=True), flush=True)
