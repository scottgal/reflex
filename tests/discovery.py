"""Black-box discovery through the published proxy, with and without visit grouping."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from http.client import HTTPConnection
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time


overlap = threading.Barrier(2)
arrived = threading.Semaphore(0)
release = threading.Event()
received = []


class Site(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.headers.get('Host') != f'127.0.0.1:{self.server.server_port}' or any(
                h.lower().startswith(('forwarded', 'x-forwarded-', 'x-reflex-', 'x-real-ip')) for h in self.headers):
            self.send_error(400)
            return
        received.append((self.command, self.path))
        self.rfile.read(int(self.headers.get('Content-Length', 0)))
        if self.path.endswith('?hold'):
            arrived.release()
            release.wait(10)
        if self.path.endswith(('?pair', '?failed-pair')):
            overlap.wait(timeout=3)
        special = {'?auth': 401, '?server': 500, '?denied': 403}
        forced = next((code for suffix, code in special.items() if self.path.endswith(suffix)), None)
        self.send_response(forced or (404 if self.path == '/missing' or self.path.endswith(('?failed', '?failed-pair')) else 200))
        content = 'text/html; charset=utf-8'
        if self.path.startswith('/assets/'):
            content = 'application/javascript'
        elif self.path.startswith('/data/') or self.path == '/mixed/item-4' or self.path.endswith('?json'):
            content = 'application/vnd.example+json'
        elif self.path == '/bundle':
            content = 'text/css'
        elif self.path == '/logo':
            content = 'image/svg+xml'
        self.send_header('Content-Type', content)
        self.end_headers()
        self.wfile.write(b'{}')

    do_POST = do_GET

    def log_message(self, *args):
        pass


def request(path, method='GET', host=None, body=None, media=None, client=None, retry=None, visit=None, workflow='reader'):
    conn = HTTPConnection('127.0.0.1', 8090, timeout=4)
    headers = {'X-Forwarded-For': '192.0.2.1', 'X-Reflex-Visit': 'private', 'Forwarded': 'for=example'}
    if client is not None:
        headers.update({'X-Reflex-Client-IP': client, 'X-Reflex-Workflow': 'sign-in'})
    if visit is not None:
        headers.update({'Cookie': f'visit={visit}', 'X-Reflex-Visit': visit, 'X-Reflex-Workflow': workflow})
    if host:
        headers['Host'] = host
    if media:
        headers['Content-Type'] = media
    conn.request(method, path, headers=headers, body=body)
    response = conn.getresponse()
    response.read()
    conn.close()
    if retry is not None:
        assert 1 <= int(response.getheader('Retry-After')) <= retry
    return response.status


@contextmanager
def running(*args):
    log = []
    process = subprocess.Popen([exe, *args], cwd=root, env=env, stdout=subprocess.PIPE, text=True)
    try:
        for _ in range(100):
            assert process.poll() is None
            try:
                assert request('/') == 200
                break
            except ConnectionRefusedError:
                time.sleep(.05)
        else:
            raise RuntimeError('Proxy did not start')
        yield log
    finally:
        process.terminate()
        output, _ = process.communicate(timeout=5)
        assert process.returncode == 0, output
        log.append(output)
        print(output)


def command(*args, expected=0):
    result = subprocess.run([exe, *args], cwd=root, env=env, timeout=5, capture_output=True, text=True)
    assert result.returncode == expected, result.stderr
    return result.stdout + result.stderr


exe = str(Path(sys.argv[1]).resolve())
with ThreadingHTTPServer(('127.0.0.1', 0), Site) as site, tempfile.TemporaryDirectory() as temp:
    threading.Thread(target=site.serve_forever, daemon=True).start()
    root = Path(temp)
    env = {k: v for k, v in os.environ.items() if not k.startswith('REFLEX_')}
    env['REFLEX_ORIGIN'] = f'http://127.0.0.1:{site.server_port}'
    proposal = root / 'reflex.proposed.json'
    with running():
        assert request('/', host='unrelated.invalid') == 400
        assert request('/bundle') == request('/logo') == 200
        # One clean burst, then two overlapping requests with different outcomes.
        assert request('/mixed-burst') == 200
        with ThreadPoolExecutor(2) as pool:
            assert list(pool.map(request, ['/mixed-burst?pair', '/mixed-burst?failed-pair'])) == [200, 404]
        for n in range(10):
            assert request('/docs/start?draft=secret') == 200
        for n in range(20):
            assert request('/missing') == 404
    early = json.loads((root / 'reflex.inventory.json').read_text())['routes']
    assert early['GET /missing']['statusCodes'] == {'404': 20}
    assert early['GET /missing']['responses'] == {'error': 20}
    assert early['GET /missing']['groups']['all']['samples'] == 0
    mixed = early['GET /mixed-burst']
    assert mixed['responses'] == {'page': 2, 'error': 1}
    assert mixed['groups']['all']['peakCounts'] == {'1': 1}, mixed
    assert not proposal.exists()
    assert early['GET /docs/start']['groups']['all']['samples'] == 10
    with running() as resumed:
        for n in range(10):
            assert request('/docs/start?draft=secret') == 200
        for n in range(20):
            assert request(f'/data/{n}') == 200
            assert request(f'/data/{n}', 'POST', body=b'{}', media='application/json') == 200
        assert request('/bundle') == request('/logo') == 200
        assert request('/data/123e4567-e89b-12d3-a456-426614174000') == 200
    assert 'Resumed learn' in resumed[0]
    database = root / 'reflex.db'
    assert all(value not in database.read_bytes() for value in (b'secret', b'private', b'192.0.2.1'))
    raw = proposal.read_text()
    assert 'transitions' not in json.loads(raw)  # never infer a visit from an IP
    assert 'secret' not in raw and 'private' not in raw
    data = json.loads(raw)
    routes = data['routes']
    assert routes['GET /docs/start']['responses'] == {'page': 20}
    assert routes['GET /data/{id}']['responses'] == {'json': 21}
    assert routes['POST /data/{id}']['groups']['all']['samples'] == 20
    assert routes['POST /data/{id}']['request'] == dict(successes=20, formats=['json'], blockVariance=True, maxDeclaredBytes=4096)
    for asset in ['/logo', '/bundle']:
        assert routes['GET ' + asset]['responses'] == {'resource': 2}
        assert routes['GET ' + asset]['groups']['all']['usualPeak'] is None
    proposal.write_text(raw.replace('"perIp":', '"perIp": 1, "perIp":'))
    command('approve', expected=2)
    assert not (root / 'reflex.json').exists()
    entry = routes['GET /data/{id}']
    for invalid in [{'rate': 0}, {'pressure': 10}, {'ratte': 1}]:
        routes['GET /data/{id}'] = {**entry, **invalid}
        proposal.write_text(json.dumps(data))
        command('approve', expected=2)
    routes['GET /data/{id}'] = entry
    entry['rate'] = 1
    proposal.write_text(json.dumps(data))
    command('approve')
    with running('enable'):
        assert request('/data/2') == 200
        assert request('/data/3') == 503
        assert request('/data/3', 'POST', body=b'{}', media='application/json; charset=utf-8') == request('/docs/start') == request('/new') == 200
    for mode in ('observe', 'enable'):
        with running(mode) as log:
            cases = [
                ('/docs/start', 'POST', None, None, 403),
                ('/data/7', 'POST', b'{}', 'text/plain', 415),
                ('/data/8', 'POST', b' ' * 4095 + b'{}', 'application/json', 413),
            ]
            for path, method, body, media, code in cases:
                before = len(received)
                assert request(path, method, body=body, media=media) == (code if mode == 'enable' else 200)
                assert len(received) == before + int(mode == 'observe')
            assert request('/data/9', 'POST', body=b' ' * 4094 + b'{}', media='application/json') == 200
            assert request('/logo', 'POST') == 200  # one observation is insufficient
            assert request('/new', 'POST') == 200
            release.clear()
            with ThreadPoolExecutor(4) as pool:
                held = [pool.submit(request, '/docs/start?hold') for _ in range(4)]
                try:
                    assert all(arrived.acquire(timeout=3) for _ in held)
                    before = len(received)
                    assert request('/docs/start') == (429 if mode == 'enable' else 200)
                    assert len(received) == before + int(mode == 'observe')
                finally:
                    release.set()
                assert all(job.result() == 200 for job in held)
            assert request('/docs/start') == 200
        assert '403 POST /docs/start: method outside' in log[0]
        assert '413 POST /data/{id}: declared 4097 bytes, limit 4096' in log[0]
        assert '415 POST /data/{id}: format text, expected json' in log[0]
        assert '429 GET /docs/start: concurrent 5, limit 4' in log[0]
        assert '1 method (403), 1 size (413), 1 format (415), 1 over 4x peak (429)' in log[0], log
    frozen = (root / 'reflex.json').read_bytes()
    pin = hashlib.sha256(frozen).hexdigest()
    for mode in ('observe', 'enable'):
        if mode == 'enable':
            env['REFLEX_LOCKDOWN'] = pin
        with running(mode) as log:
            for _ in range(20):
                assert request('/docs/start') == 200
            assert request('/docs/start?failed') == 404
            assert request('/docs/start?json') == 200
            with ThreadPoolExecutor(2) as pool:
                for _ in range(3):
                    assert list(pool.map(request, ['/docs/start?pair'] * 2)) == [200, 200]
            assert request('/news?draft=private') == 200
        assert log[0].count('Policy unchanged.') == 1 and log[0].index('Policy unchanged.') < log[0].index('Peak arrivals')
        assert f'Resumed {mode}' in log[0]
        bursts = 27 if mode == 'enable' else 26
        assert f'policy peak 1, recent burst p95 2 ({bursts} successful bursts)' in log[0], log
        assert 'GET /docs/start: new response kind json (1)' in log[0]
        assert 'Outside policy: GET /news (1)' in log[0] and "draft=private" not in log[0]
        assert (root / 'reflex.json').read_bytes() == frozen == proposal.read_bytes()
    assert 'Lockdown.' in log[0]
    with sqlite3.connect(database) as db:
        assert db.execute("SELECT sum(refusals) FROM history WHERE mode='enable'").fetchone()[0] == 5
        assert db.execute("SELECT count(*) FROM checkpoints").fetchone()[0] == 3
        assert db.execute("PRAGMA integrity_check").fetchone()[0] == 'ok'
    for mode in ('learn', 'approve', 'observe'):
        assert 'Lockdown requires' in command(mode, expected=2)
    approved = root / 'reflex.json'
    approved.write_bytes(frozen + b' ')
    assert 'mismatch' in command('enable', expected=2)
    approved.write_bytes(frozen)
    del env['REFLEX_LOCKDOWN']
    changed = json.loads(frozen)
    changed['routes']['GET /docs/start']['groups']['all']['usualPeak'] = 3
    proposal.write_text(json.dumps(changed))
    assert 'peak: 1 -> 3' in command('approve', expected=2)
    assert 'mismatch' in command('approve', pin, expected=2)
    assert approved.read_bytes() == frozen
    proposal.write_bytes(frozen)
    env.update(REFLEX_PEAKS='obsolete', REFLEX_ENABLE='1')
    with running():
        assert request('/data/2') == request('/data/3') == 200
    env['REFLEX_ORIGIN'] = 'http://127.0.0.1:8081'
    command('enable', expected=2)
    env['REFLEX_ORIGIN'] = 'http://localhost:8090'
    command('learn', expected=2)
    env['REFLEX_ORIGIN'] = f'http://127.0.0.1:{site.server_port}'
    with running('learn', '--fresh'):
        with ThreadPoolExecutor(2) as pool:
            for n in range(20):
                paths = [f'/posts/a-story-{2*n+i}?pair' for i in range(2)]
                assert list(pool.map(request, paths)) == [200, 200]
        for n in range(6):
            assert request(f'/assets/site.{n:08x}.js') == 200
            assert request(f'/data/read-item-{n}') == 200
            assert request(f'/mixed/item-{n}') == 200
            assert request(f'/popular/item-{n}') == 200
            assert request(f'/posts/save-item-{n}', 'POST') == 200
        for _ in range(20):
            assert request('/popular/item-0') == 200
        assert request('/posts/index') == 200
    inventory = json.loads((root / 'reflex.inventory.json').read_text())['routes']
    assert 'GET /docs/start' not in inventory
    assert inventory['GET /posts/a-story-0']['groups']['all']['peakCounts'] == {'1': 1}
    data = json.loads(proposal.read_text())
    routes = data['routes']
    family = routes['GET /posts/{slug}']
    assert family['groups']['all']['peakCounts'] == {'2': 20}
    assert family['groups']['all']['usualPeak'] == 2 and len(family['members']) == 40
    assert routes['GET /assets/site.{hash}.js']['responses'] == {'resource': 6}
    assert 'GET /data/{slug}' not in routes and 'POST /posts/{slug}' not in routes
    assert 'GET /posts/index' in routes
    assert 'GET /mixed/{slug}' not in routes and 'GET /popular/{slug}' not in routes
    assert routes['GET /popular/item-0']['groups']['all']['samples'] == 21
    for invalid in ('GET /mixed/item-4', family['members'][0], 'POST /posts/a-story-1'):
        family['members'].append(invalid)
        proposal.write_text(json.dumps(data))
        command('approve', expected=2)
        family['members'].pop()
    family['rate'] = 1
    proposal.write_text(json.dumps(data))
    digest = hashlib.sha256(proposal.read_bytes()).hexdigest()
    assert digest.upper() in command('approve', expected=2)
    command('approve', digest)
    assert (root / 'reflex.json.previous').read_bytes() == frozen
    with running('enable'):
        assert request('/posts/a-story-0') == 200
        assert request('/posts/a-story-1') == 503
        assert request('/posts/new-story') == request('/posts/index') == 200
        assert request('/posts/a-story-1', 'POST') == 403
    # Representative protected operation. Only the selected upstream outcome counts.
    target = routes['GET /posts/index']
    target['ban'] = dict(status=500, after=2, seconds=4)
    proposal.write_text(json.dumps(data))
    assert '4xx' in command('approve', expected=2)
    target['ban']['status'] = 401
    proposal.write_text(json.dumps(data))
    command('approve', hashlib.sha256(proposal.read_bytes()).hexdigest())
    with running('observe') as preview:
        assert request('/posts/index?auth') == request('/posts/index?auth') == 401
        assert request('/posts/index') == 200
    assert 'Temporary bans: 1 would block' in preview[0]
    with running('enable'):
        for _ in range(2):
            assert request('/posts/index?server') == 500
            assert request('/posts/index?denied') == 403
        assert request('/posts/index?auth') == 401
    with running('enable'):
        assert request('/posts/index?auth') == 401
        before = len(received)
        assert request('/posts/index') == 429 and len(received) == before
        assert request('/posts/new-story') == 200
    with running('enable') as active:
        assert request('/posts/index') == 429
        time.sleep(4.1)
        assert request('/posts/index') == 200
    assert 'Temporary bans: 1 blocked' in active[0]
    assert 'Origin totals: 200=1, 401=2, 403=2, 500=2.' in active[0]
    # The same reviewed route behind an ingress, with two independent clients.
    env['REFLEX_TRUST_INGRESS'] = '1'
    data['grouping'] = 'ingress'
    login = routes['GET /popular/item-0']
    login['groups']['sign-in'] = login['groups'].pop('all')
    login.update(pressure=1, capacity=2, ban=dict(status=401, after=2, seconds=60))
    data['routes'] = {'GET /login': login}
    proposal.write_text(json.dumps(data))
    command('approve', hashlib.sha256(proposal.read_bytes()).hexdigest())
    a, b = '192.0.2.10', '192.0.2.11'
    with running('observe') as dry:
        release.clear()
        with ThreadPoolExecutor(1) as pool:
            held = pool.submit(request, '/login?hold', client=a)
            try:
                assert arrived.acquire(timeout=3)
                # Forwarded in preview, but enforcement would have deferred this request.
                assert request('/login?auth', client=a) == 401
            finally:
                release.set()
            assert held.result() == 200
        assert request('/login?auth', client=a) == 401
        assert request('/login', client=a) == 200
    assert 'Temporary bans: 0 would block' in dry[0]
    assert 'Preview concurrency limits: 429: 1' in dry[0]
    assert 'Origin totals: 200=2, 401=2.' in dry[0]
    with running('enable'):
        for client in (a, b, a):
            assert request('/login?auth', client=client) == 401
        assert request('/login', client=b) == 200
        assert request('/login', client=a, retry=60) == 429
    with running('enable') as clients:
        before = len(received)
        assert request('/login', client='::ffff:' + a, retry=60) == 429
        assert len(received) == before
        assert request('/login', client=b) == 200
        assert request('/login?auth', client=b) == 401
        assert request('/login', client=b, retry=60) == 429
    assert 'Temporary bans: 2 blocked' in clients[0]
    assert a not in clients[0] and b not in clients[0]
    # Learn across distinct filenames and numeric directories, without a ready
    # concurrency group. A failed request must not teach a new extension.
    with running('learn', '--fresh'):
        for n in range(10):
            assert request(f'/files/{n}/doc{n}.PDF', client=a) == 200
        assert request('/files/42/example.exe?failed', client=a) == 404
    with running('learn'):
        for n in range(10, 20):
            assert request(f'/files/{n}/doc{n}.pdf', client=b) == 200
    paths = json.loads(proposal.read_text())
    directory = paths['directories']['GET /files/{id}/']
    assert directory == {'block': False, 'extensions': {'.pdf': 20}}
    with running('observe') as log:
        assert request('/files/42/new.exe', client=a) == 200
        assert request('/.git/config', client=b) == 200
        assert request('/other', client=b) == 200
    assert 'Review GET /files/{id}/new.exe: unfamiliar extension' in log[0]
    assert 'Would block for paths: 1 probes, 0 extensions' in log[0]
    assert 'Temporary bans: 1 would block' in log[0]
    directory['block'] = True
    paths['probes']['seconds'] = 4
    proposal.write_text(json.dumps(paths))
    command('approve', hashlib.sha256(proposal.read_bytes()).hexdigest())
    with running('enable'):
        for path in ('/.github/example', '/.environment', '/wp-login.php', '/ok?x=.env',
                     '/files/91/image.Pdf', '/other/91/new.exe'):
            assert request(path, client=a) == 200
        before = len(received)
        assert request('/files/91/new.exe', client=a) == 403
        assert request('/files/91/other.pdf', client=a) == 200
        assert request('/.env', client=a) == 403
        assert request('/unrelated', client=a, retry=4) == 429
        assert len(received) == before + 1
        assert request('/unrelated', client=b) == 200
    with running('enable'):
        assert request('/unrelated', client=a) == 429
        assert request('/nested/.GIT/config', client=b) == 403
        time.sleep(4.1)
        assert request('/unrelated', client=a) == 200
    paths['probes'].update(wordpress=True, after=2)
    proposal.write_text(json.dumps(paths))
    command('approve', hashlib.sha256(proposal.read_bytes()).hexdigest())
    with running('enable'):
        assert request('/wp-admin/', client=b) == 403
        assert request('/ok', client=b) == 200
        assert request('/.env.local', client=b) == 403
        assert request('/ok', client=b) == 429
        assert request('/ok', client=a) == 200
    # Same endpoints, same counts and responses. Only the order changes.
    del env['REFLEX_TRUST_INGRESS']
    env['REFLEX_VISIT_COOKIE'] = 'visit'
    for batch in range(2):
        with running('learn'):
            for i in range(10):
                visit = f'customer-private-{i + 10*batch}'
                for path in ('/shelf', '/bundle', f'/data/{i}', f'/download/{i}'):
                    assert request(path, visit=visit) == 200
    data = json.loads(proposal.read_text())
    assert 'customer-private-' not in proposal.read_text()
    assert data['transitions'] == [
        dict(group='all', source='GET /shelf', target='GET /data/{id}', count=20),
        dict(group='all', source='GET /data/{id}', target='GET /download/{id}', count=20)]
    command('approve', hashlib.sha256(proposal.read_bytes()).hexdigest())
    for mode in ('observe', 'enable'):
        with running(mode) as normal:
            for path in ('/shelf', '/data/77', '/download/77'):
                assert request(path, visit='ordinary') == 200
            assert request('/shelf', visit='separate-a') == 200
            assert request('/download/55', visit='separate-b') == 200
            assert request('/shelf', visit='gap') == 200
            assert request('/data/2?failed', visit='gap') == 404
            assert request('/download/2', visit='gap') == 200
            assert request('/shelf', visit='outside') == request('/unknown', visit='outside') == 200
            assert request('/download/1', visit='outside') == 200
        assert 'Review transition' not in normal[0]
        with running(mode) as changed:
            for path in ('/shelf', '/download/77', '/data/77'):
                assert request(path, visit='changed') == 200
        assert 'Review transition [all]: GET /shelf -> GET /download/{id} (0 of 20 reviewed departures' in changed[0]
        assert changed[0].count('Review transition') == 1
    with running('observe') as overlapping:
        # Match the changed visit above, then check that a late shelf response
        # cannot overwrite the newer download and create a second shelf departure.
        for key, last in [('tabs', '/data/77'), ('late', '/download/3')]:
            release.clear()
            with ThreadPoolExecutor(1) as pool:
                held = pool.submit(request, '/shelf?hold', visit=key)
                try:
                    assert arrived.acquire(timeout=3)
                    assert request('/download/77', visit=key) == 200
                finally:
                    release.set()
                assert held.result() == 200
                assert request(last, visit=key) == 200
    assert 'Review transition' not in overlapping[0]
    assert approved.read_bytes() == proposal.read_bytes()
    # Leave one slot free. Only an unfamiliar approach to the busy GET
    # should trigger the optional one-second backoff.
    target = data['routes']['GET /download/{id}']
    target.update(pressure=1, capacity=2)
    for opt_in, mode, departures, arrivals in [
            (False, 'enable', 20, 20), (True, 'observe', 19, 20), (True, 'observe', 20, 19),
            (True, 'observe', 20, 20), (True, 'enable', 20, 20)]:
        data['transitions'][0]['count'] = departures
        data['transitions'][1]['count'] = arrivals
        expect_defer = opt_in and min(departures, arrivals) >= 20
        if opt_in:
            target['deferUnseen'] = True
        proposal.write_text(json.dumps(data))
        if mode == 'enable':
            command('approve', hashlib.sha256(proposal.read_bytes()).hexdigest())
        with running(mode) as trace:
            assert request('/data/77', visit='familiar') == request('/download/77', visit='familiar') == 200
            assert request('/shelf', visit='quiet') == request('/download/77', visit='quiet') == 200
            release.clear()
            with ThreadPoolExecutor(1) as pool:
                held = pool.submit(request, '/download/1?hold', visit='other')
                try:
                    assert arrived.acquire(timeout=3)
                    assert request('/data/77', visit='known') == request('/download/77', visit='known') == 200
                    assert request('/download/77') == 200
                    assert request('/shelf', visit='new') == 200
                    before = len(received)
                    if mode == 'enable' and expect_defer:
                        assert request('/download/77', visit='new', retry=1) == 429
                        assert len(received) == before
                    else:
                        assert request('/download/77', visit='new') == 200
                        assert len(received) == before + 1
                finally:
                    release.set()
                assert held.result() == 200
            assert request('/download/77', visit='new') == 200
        assert ('unseen under pressure' in trace[0]) == expect_defer
        if expect_defer:
            assert 'GET /shelf -> GET /download/{id}' in trace[0]
            assert '1 for transitions unseen under pressure' in trace[0]
            assert 'concurrency limits: 429: 1, 503: 0' in trace[0]
    with running('enable') as full:
        release.clear()
        with ThreadPoolExecutor(2) as pool:
            held = [pool.submit(request, '/download/1?hold', visit=k) for k in ('one', 'two')]
            try:
                assert all(arrived.acquire(timeout=3) for _ in held)
                assert request('/data/77', visit='familiar') == 200
                assert request('/download/77', visit='familiar', retry=1) == 503
                assert request('/shelf', visit='full') == 200
                assert request('/download/3', visit='full', retry=1) == 503
            finally:
                release.set()
            assert all(h.result() == 200 for h in held)
    assert 'unseen under pressure' not in full[0]
    del target['deferUnseen']
    data['transitions'][0]['count'] = 19
    proposal.write_text(json.dumps(data))
    with running('observe') as sparse:
        assert request('/shelf', visit='few') == request('/download/3', visit='few') == 200
    assert 'Review transition' not in sparse[0]
    data['transitions'].append(data['transitions'][0])
    proposal.write_text(json.dumps(data))
    assert 'duplicate transition' in command('approve', expected=2)
    del env['REFLEX_VISIT_COOKIE']
    env['REFLEX_TRUST_INGRESS'] = '1'
    data['grouping'] = 'ingress'
    data['transitions'] = [dict(group='reader', source='GET /shelf', target='GET /data/{id}', count=20)]
    proposal.write_text(json.dumps(data))
    with running('observe') as grouped:
        for first, second in [('reader', 'editor'), ('editor', 'reader'), ('editor', 'editor'), ('reader', 'reader')]:
            key = first + second
            assert request('/shelf', visit=key, workflow=first) == 200
            assert request('/download/5', visit=key, workflow=second) == 200
    assert 'Review transition [reader]: GET /shelf -> GET /download/{id} (0 of 20 reviewed departures, 1 this run)' in grouped[0]
    assert grouped[0].count('Review transition') == 1
    site.shutdown()
print('Passed independent discovery, policy isolation, forwarding and startup checks.')
