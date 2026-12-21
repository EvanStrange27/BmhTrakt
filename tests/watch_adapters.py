"""Offline JSON-lines contract and write tests. No accounts or network calls."""
import hashlib
import json
import pathlib
import subprocess
import sys
import tempfile
import unittest

BRIDGE = pathlib.Path(__file__).resolve().parents[1] / 'src/BmhTrakt/Watch'
OWNER = hashlib.sha256(b'viewer').hexdigest()

PY_API = '''
class ImdbError(Exception):
    pass

class ImdbApi:
    def __init__(self, config):
        self.score = None
        self.watched = False

    def _graphql(self, query, inputs, name):
        user = {'profile': {'userId': 'viewer'}}
        if name == 'WatchIdentity':
            assert 'userId' in query and 'userWatchedTitles' not in query and not inputs
            return dict(user=user)
        if name == 'WatchHistory':
            return dict(user=user, userWatchedTitles=dict(total=0, edges=[], pageInfo=dict(hasNextPage=False)))
        if name == 'SeriesEpisodes':
            assert 'series' in query and 'releaseDate' in query
            title_id = inputs['id']
            series = dict(series=dict(id=title_id), displayableEpisodeNumber=dict(
                displayableSeason=dict(season='2'), episodeNumber=dict(episodeNumber='9')))
            episode = dict(id='tt1122334', titleType=dict(id='tvEpisode'), series=series,
                           releaseDate=dict(year=2025, month=2, day=4))
            page = dict(total=1, edges=[dict(node=episode)], pageInfo=dict(hasNextPage=False))
            return dict(user=user, title=dict(id=title_id, titleType=dict(id='tvSeries'), episodes=dict(episodes=page)))
        if name == 'WatchTitle':
            return dict(user=user, title=dict(id=inputs['id'], titleType=dict(id='movie'),
                titleText=dict(text='Example'), userRating=dict(value=self.score),
                userWatchedStatus=dict(isWatched=self.watched, firstWatched=None)))
        assert name == 'MarkTitle' and 'addWatchedTitle' in query and not self.watched
        self.watched = True
        return dict(addWatchedTitle=dict(success=True))

    def set_my_rating(self, title, rating):
        assert self.score is None
        self.score = rating
        self.watched = True
'''

JS_RECORD = '''
let state = {id:'1', status:'none', private:false, rating:null, tags:['original'], comment:'original'};
export async function getPersonalRecord() { return {...state}; }
export async function editPersonalRecord(kind,id,patch,session,dry) {
    if (kind !== 'movie' || id !== state.id || dry || ('rating' in patch && state.rating != null) ||
        ('status' in patch && state.status === 'collect') || 'tags' in patch || 'comment' in patch)
        throw new Error('overwriting existing record');
    state = {...state,...patch};
    return {after:state,verified:true,dryRun:false};
}
'''


class AdapterTest(unittest.TestCase):
    def exercise(self, command, ident):
        reads = dict(op='read', id=ident, owner=OWNER)
        write = dict(op='write', id=ident, owner=OWNER, kind='movie', private=True, add=True, rating=None)
        calls = [
            dict(op='history', owner=None, cursor=None, limit=15),
            dict(op='history', owner='old', cursor='15', limit=15),
            dict(write, owner=None), dict(write, owner='wrong'), dict(write, add=False, rating=4),
            reads, write, write, dict(write, rating=4, add=False), dict(write, rating=1),
            reads, dict(write, id='../../../invalid'), dict(op='identity')
        ]
        result = subprocess.run(command, input=''.join(json.dumps(msg) + '\n' for msg in calls),
                                text=True, capture_output=True, check=True, timeout=15)
        rows = list(map(json.loads, result.stdout.splitlines()))
        self.assertEqual(len(rows), len(calls))
        self.assertEqual(rows[0]['data']['owner'], OWNER)
        self.assertEqual([r['error'] for r in rows[1:5]], ['account'] * 3 + ['verify'])
        self.assertFalse(rows[5]['data']['watched'])
        self.assertTrue(rows[6]['data']['watched'])
        self.assertIsNone(rows[6]['data']['rating'])
        self.assertEqual(rows[6], rows[7])
        self.assertEqual([r['data']['rating'] for r in rows[8:11]], [4] * 3)
        self.assertIn('error', rows[11])
        self.assertEqual(rows[12], {'data': {'owner': OWNER}})
        for secret_field in ('tags', 'comment', 'cookies'):
            self.assertNotIn('"' + secret_field + '"', result.stdout)
        return rows

    def test_imdb(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = pathlib.Path(temp)
            module = folder / 'imdb_personal'
            module.mkdir()
            (module / '__init__.py').touch()
            (module / 'api.py').write_text(PY_API)
            (module / 'config.py').write_text('def load_config(): return None\n')
            path = folder / 'offline.py'
            path.write_bytes((BRIDGE / 'Imdb.py').read_bytes())
            self.exercise([sys.executable, '-S', str(path)], 'tt1234567')
            query = dict(op='episodes', id='tt1234567', owner=OWNER)
            commands = [query, dict(query, owner='old'), dict(query, op='write', parent='tt8888888',
                                                             kind='movie', add=True, season=2, episode=9)]
            tests = subprocess.run([sys.executable, '-S', str(path)],
                                   input=''.join(json.dumps(x) + '\n' for x in commands),
                                   text=True, capture_output=True, check=True, timeout=10)
            catalog, other, rejected = map(json.loads, tests.stdout.splitlines())
            self.assertEqual(catalog['data'], dict(parent=query['id'], total=1, cursor=None, owner=OWNER, items=[
                dict(id='tt1122334', season=2, episode=9, date='2025-02-04')]))
            self.assertEqual([other['error'], rejected['error']], ['account', 'mapping'])

    def test_douban(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = pathlib.Path(temp)
            (folder / 'package.json').write_text('{"type":"module"}')
            (folder / 'auth.js').write_text("export async function ensureAuth() {return {accountId:'viewer'};}")
            cheerio = folder / 'node_modules/cheerio'
            cheerio.mkdir(parents=True)
            (cheerio / 'index.js').write_text("""
                module.exports = {load: () => selector => {
                    const node = {first: () => node, attr: () => '', length: 0,
                        text: () => selector === '#info' ? 'IMDb: tt1234567' : 'Example'};
                    return node;
                }};
            """)
            api = folder / 'api'
            api.mkdir()
            (api / 'collection.js').write_text('export async function loadAuthenticatedUserCollectionPage() '
                                               '{ return {total:0,items:[],nextStart:null}; }')
            (api / 'record.js').write_text(JS_RECORD)
            (api / 'common.js').write_text("export const BASE='', fetchHtml=async () => 'example';")
            (api / 'search.js').write_text('export const searchMovies=null;')
            rows = self.exercise(['node', str(BRIDGE / 'Douban.mjs'), str(folder)], '1')
            self.assertTrue(rows[6]['data']['private'])
            write = dict(op='write', id='1', owner=OWNER, kind='movie', private=True, add=True, expected='tt1234567')
            calls = [dict(write, kind='series'), dict(write, expected='tt2222222'), write]
            r = subprocess.run(['node', str(BRIDGE / 'Douban.mjs'), str(folder)],
                               input=''.join(json.dumps(x) + '\n' for x in calls), capture_output=True,
                               text=True, check=True, timeout=10)
            results = list(map(json.loads, r.stdout.splitlines()))
            self.assertEqual([x['error'] for x in results[:2]], ['mapping', 'mapping'])
            self.assertTrue(results[2]['data']['watched'])


if __name__ == '__main__':
    unittest.main()
