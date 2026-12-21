"""Refresh the optional, public Wikidata crosswalk. No user library is involved."""
import collections
import gzip
import json
import pathlib
import re
import urllib.parse
import urllib.request


def select(query):
    uri = 'https://query.wikidata.org/sparql?' + urllib.parse.urlencode(
        {'format': 'json', 'query': query})
    request = urllib.request.Request(uri, headers={
        'User-Agent': 'BmhTrakt/1.5 (https://github.com/EvanStrange27/BmhTrakt)',
        'Accept-Encoding': 'gzip'
    })
    with urllib.request.urlopen(request, timeout=100) as response:
        data = response.read()
        if response.headers.get('Content-Encoding') == 'gzip':
            data = gzip.decompress(data)
    return json.loads(data)['results']['bindings']


def pairs():
    # Series IDs are never treated as seasons. Only a separate season statement
    # with an explicit ordinal can suggest a season, and must be confirmed.
    for row in select("SELECT ?d ?i WHERE { ?f wdt:P4529 ?d; wdt:P345 ?i. }"):
        yield row['d']['value'], row['i']['value'], '0'
    for row in select("""SELECT ?d ?i ?s WHERE {
        ?f wdt:P31 wd:Q3464665; wdt:P4529 ?d; p:P179 ?statement.
        ?statement ps:P179 ?series; pq:P1545 ?s.
        ?series wdt:P345 ?i.
    }"""):
        yield row['d']['value'], row['i']['value'], row['s']['value']


if __name__ == '__main__':
    raw = {(d, i, s) for d, i, s in pairs()
           if re.fullmatch(r'[1-9][0-9]{1,11}', d)
           and re.fullmatch(r'tt[0-9]{5,12}', i)
           and re.fullmatch(r'0|[1-9][0-9]{0,2}', s)}
    sources = collections.Counter(d for d, _, _ in raw)
    targets = collections.Counter((i, s) for _, i, s in raw)
    rows = sorted(f'{d}\t{i}\t{s}\n' for d, i, s in raw
                  if sources[d] == targets[(i, s)] == 1)
    if len(rows) < 50000:
        raise ValueError("Incomplete Wikidata result, keeping existing index")
    output = pathlib.Path(__file__).resolve().parents[1] / 'src/BmhTrakt/Watch/Wikidata.tsv.gz'
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_bytes(gzip.compress(''.join(rows).encode('ascii'), mtime=0))
    print(len(rows), 'unambiguous mappings,', sum(not r.endswith('\t0\n') for r in rows), 'seasons')
