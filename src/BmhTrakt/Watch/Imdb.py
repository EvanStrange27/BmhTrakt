"""Small JSON-lines adapter for the installed imdb-personal-mcp environment."""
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


def check(ok, code='schema'):
    if not ok:
        raise ValueError(code)


def identity(data, req):
    user = ((data.get('user') or {}).get('profile') or {}).get('userId')
    check(user, 'login')
    owner = hashlib.sha256(user.encode('utf8')).hexdigest()
    initial = req['op'] == 'history' and req.get('cursor') is None and req.get('owner') is None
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


def handle(api, req):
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
