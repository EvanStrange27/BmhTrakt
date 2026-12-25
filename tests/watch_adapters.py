"""Offline JSON-lines contract and write tests. No accounts or network calls."""
import hashlib
import json
import os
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

PY_GROUPS = '''
import json
import sys

class ImdbError(Exception):
    def __init__(self, code, message):
        self.code = code
        super().__init__(message)

class ImdbApi:
    def __init__(self, config):
        self.watched = {'tt1111111'}
        self.failure = FAILURE

    def title(self, key):
        return dict(id=key, titleType=dict(id='movie'), userRating=dict(value=8 if key == 'tt1111111' else None),
                    userWatchedStatus=dict(isWatched=key in self.watched))

    def _graphql(self, query, inputs, name):
        ids = list(inputs.values())
        print(json.dumps([name, ids]), file=sys.stderr)
        user = {'profile': {'userId': 'viewer'}}
        if name in ('MarkBatch', 'WatchBatch'):
            for n, key in enumerate(ids):
                assert key not in query and f'$id{n}: ID!' in query
                field = 'title(id:' if name == 'WatchBatch' else 'addWatchedTitle(titleId:'
                assert f't{n}: {field} $id{n})' in query
        if name in ('WatchBatch', 'WatchTitle'):
            assert 'userId' in query and 'userWatchedStatus' in query and 'userRating' in query
            assert 'userWatchedTitles' not in query and 'titleText' not in query
        if name in ('MarkBatch', 'MarkTitle'):
            assert all(key not in self.watched for key in ids)
            self.watched.update(ids[:1] if FAILURE == 'partial' else ids)
        if self.failure and self.failure[0] == name:
            error = self.failure
            self.failure = None
            raise ImdbError(error[1], error[2])
        if name == 'WatchBatch':
            return dict(user=user, **{f't{i}': self.title(ids[i]) for i in reversed(range(len(ids)))})
        if name == 'WatchTitle':
            return dict(user=user, title=self.title(ids[0]))
        assert name in ('MarkBatch', 'MarkTitle')
        return {}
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
    @staticmethod
    def batch(count=3):
        return dict(op='watches', owner=OWNER, items=[
            dict(op='write', owner=OWNER, id=f'tt{n * 1111111:07d}', kind='movie', add=True, rating=None)
            for n in range(1, count + 1)])

    def grouped(self, commands, failure=None):
        with tempfile.TemporaryDirectory() as temp:
            folder = pathlib.Path(temp)
            module = folder / 'imdb_personal'
            module.mkdir()
            (module / '__init__.py').touch()
            (module / 'api.py').write_text(f'FAILURE = {failure!r}\n' + PY_GROUPS)
            (module / 'config.py').write_text('def load_config(): return None\n')
            path = folder / 'offline.py'
            path.write_bytes((BRIDGE / 'Imdb.py').read_bytes())
            run = subprocess.run([sys.executable, '-S', str(path)],
                                 input=''.join(json.dumps(x) + '\n' for x in commands),
                                 text=True, capture_output=True, check=True, timeout=10)
            rows = list(map(json.loads, run.stdout.splitlines()))
            self.assertEqual(len(rows), len(commands))
            return rows, list(map(json.loads, run.stderr.splitlines()))

    def test_imdb_groups(self):
        batch = self.batch(10)
        ids = [t['id'] for t in batch['items']]
        rows, calls = self.grouped([batch, batch])
        self.assertEqual(rows, [dict(data=[dict(id=t, watched=True, rating=8 if t == ids[0] else None)
                                         for t in ids])] * 2)
        self.assertEqual(calls, [['WatchBatch', ids], ['MarkBatch', ids[1:]], ['WatchBatch', ids[1:]],
                                 ['WatchBatch', ids]])

    def test_imdb_group_guards(self):
        batch = self.batch()
        t = batch['items'][0]
        commands = [self.batch(0), self.batch(11), dict(batch, items=[t, t]),
                    dict(batch, items=[dict(t, rating=6)]), dict(batch, items=[dict(t, add=False)]),
                    dict(batch, items=[dict(t, owner='other')]), dict(batch, items=[dict(t, kind='episode')])]
        rows, calls = self.grouped(commands)
        self.assertEqual([r['error'] for r in rows], ['batch'] * 5 + ['account', 'batch_item'])
        self.assertEqual(calls, [['WatchBatch', [t['id']]]])
        changed = dict(batch, owner='old', items=[dict(item, owner='old') for item in batch['items']])
        rows, calls = self.grouped([changed])
        self.assertEqual(rows, [{'error': 'account'}])
        self.assertEqual(len(calls), 1)

    def test_imdb_interrupted_ack(self):
        batch = self.batch()
        rows, calls = self.grouped([batch, batch], ('MarkBatch', 'HTTP_ERROR', 'connection lost'))
        self.assertEqual(rows[0], {'error': 'network'})
        self.assertTrue(all(t['watched'] for t in rows[1]['data']))
        self.assertEqual([c[0] for c in calls], ['WatchBatch', 'MarkBatch', 'WatchBatch'])
        rows, calls = self.grouped([batch, *batch['items']], 'partial')
        self.assertEqual(rows[0], {'error': 'batch_item'})
        self.assertTrue(all(t['data']['watched'] for t in rows[1:]))
        self.assertEqual([c[1] for c in calls if c[0] == 'MarkTitle'], [['tt3333333']])

    def test_imdb_errors(self):
        batch = self.batch()
        for code, detail, expected in [
            ('AUTH_REQUIRED', '', 'login'), ('ANTI_BOT', '', 'limit'), ('RATE_LIMITED', '', 'limit'),
            ('HTTP_ERROR', 'IMDb HTTP 401.', 'login'), ('BAD_RESPONSE', 'HTTP 429', 'limit'),
            ('BAD_RESPONSE', 'IMDb returned a non-JSON response (HTTP 502).', 'network'),
            ('BAD_RESPONSE', 'IMDb GraphQL: Cannot query field', 'schema'),
            ('BAD_RESPONSE', 'IMDb GraphQL: invalid title id', 'missing')
        ]:
            with self.subTest(code=code, detail=detail):
                rows, calls = self.grouped([batch], ('WatchBatch', code, detail))
                grouped_error = {'schema': 'batch', 'missing': 'batch_item'}.get(expected, expected)
                self.assertEqual(rows, [{'error': grouped_error}])
                self.assertEqual(len(calls), 1)
                rows, calls = self.grouped([batch['items'][1]], ('WatchTitle', code, detail))
                self.assertEqual(rows, [{'error': expected}])
                self.assertEqual(len(calls), 1)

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

    def test_douban_network(self):
        # MCP runs its commands in a second Node process. Simulate both levels
        # without sending any requests or opening a login window.
        env = dict(os.environ, NODE_OPTIONS='--import=' + (BRIDGE / 'DoubanNetwork.mjs').as_uri())
        probe = """
            const dns = require('node:dns');
            const assert = require('node:assert/strict');
            const failures = require('node:diagnostics_channel').channel('undici:client:connectError');
            const fail = (hostname, code, protocol='https:') =>
                failures.publish({connectParams: {hostname, protocol}, error: {code}});
            dns.setDefaultResultOrder('verbatim');
            fail('notdouban.com', 'ECONNRESET');
            fail('www.douban.com.example.org', 'ECONNRESET');
            fail('movie.douban.com', 'ECONNRESET', 'http:');
            fail('www.douban.com', 'CERT_HAS_EXPIRED');
            fail('www.douban.com', 'ENOTFOUND');
            assert.equal(dns.getDefaultResultOrder(), 'verbatim');
            fail('www.douban.com', 'ECONNRESET');
            assert.equal(dns.getDefaultResultOrder(), 'ipv6first');
            fail('movie.douban.com', 'ECONNABORTED');
            assert.equal(dns.getDefaultResultOrder(), 'ipv4first');
        """
        spawn = "require('node:child_process').execFileSync(process.execPath, ['-e',process.argv[1]])"
        subprocess.run(['node', '-e', spawn, probe], env=env, check=True, timeout=10)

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

            # A pinned identity avoids an extra profile fetch on each write.
            # Verify wrapped auth errors without reflecting a URL or details.
            (folder / 'auth.js').write_text("""
                let count = 0;
                const errors = [{code:'CHALLENGE'}, {status:403}, {status:429},
                    {code:'AUTH_REQUIRED'}, {status:401}, {code:'SCHEMA_MISMATCH'},
                    {code:'CONTENT_TYPE'}, {status:404}, {code:'NETWORK'}, {status:503}];
                export async function ensureAuth() {
                    if (count++ === 0) return {accountId:'viewer'};
                    throw new Error('登录', {cause: errors.shift()});
                }
            """, encoding='utf8')
            expected = ['limit'] * 3 + ['login'] * 2 + ['schema'] * 2 + ['missing', 'network', 'network']
            calls = [dict(op='identity'), write, write] + [dict(op='identity')] * len(expected)
            r = subprocess.run(['node', str(BRIDGE / 'Douban.mjs'), str(folder)],
                               input=''.join(json.dumps(x) + '\n' for x in calls), capture_output=True,
                               text=True, check=True, timeout=10)
            rows = list(map(json.loads, r.stdout.splitlines()))
            self.assertEqual(rows[0]['data']['owner'], OWNER)
            self.assertTrue(rows[1]['data']['private'] and rows[1] == rows[2])
            self.assertEqual(rows[3:], [{'error': code} for code in expected])


if __name__ == '__main__':
    unittest.main()
