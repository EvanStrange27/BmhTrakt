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


def item(t, watched):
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
    check(isinstance(watched.get('isWatched'), bool) and 'userRating' in t)
    return dict(id=t['id'], title=t['titleText']['text'], kind=kind,
                original=(t.get('originalTitleText') or {}).get('text'),
                year=(t.get('releaseYear') or {}).get('year'),
                rating=(t['userRating'] or {}).get('value'),
                watched=watched['isWatched'], at=watched.get('firstWatched'),
                parent=parent.get('id'), show=(parent.get('titleText') or {}).get('text'),
                season=number((pos.get('displayableSeason') or {}).get('season')),
                episode=number((pos.get('episodeNumber') or {}).get('episodeNumber')))


def read(api, req):
    data = api._graphql(TITLE, {'id': req['id']}, 'WatchTitle')
    identity(data, req)
    t = data.get('title')
    check(t and t['id'] == req['id'], 'missing')
    return item(t, t['userWatchedStatus'])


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
    check(req.get('owner') and req.get('kind') in ('movie', 'episode') and
          before['kind'] == req['kind'], 'mapping')
    if req.get('parent'):
        check(before['parent'] == req['parent'] and before['season'] == req.get('season') and
              before['episode'] == req.get('episode'), 'mapping')
    check(req.get('add') is True or before['watched'], 'verify')
    score = req.get('rating')
    check(score is None or type(score) is int and 1 <= score <= 10)
    if before['watched'] and (score is None or before['rating'] is not None):
        return before
    # IMDb counts a rating as a watch. Never manufacture a score to mark a title.
    if score is not None and before['rating'] is None:
        api.set_my_rating(req['id'], score)
    elif not before['watched']:
        answer = api._graphql(MARK, {'id': req['id']}, 'MarkTitle')
        check(answer['addWatchedTitle']['success'] is True, 'verify')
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
            res = {'error': {'AUTH_REQUIRED': 'login', 'ANTI_BOT': 'limit',
                             'RATE_LIMITED': 'limit'}.get(ex.code, 'network')}
        except ValueError as ex:
            res = {'error': str(ex) if str(ex) in ('login', 'account', 'missing', 'verify', 'mapping') else 'schema'}
        except Exception:
            res = {'error': 'schema'}
        print(json.dumps(res, ensure_ascii=True), flush=True)
