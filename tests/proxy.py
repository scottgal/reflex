"""Loopback smoke test for the published native executable. Run from the repo root."""
from concurrent.futures import ThreadPoolExecutor
from http.client import HTTPConnection
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import tempfile
import subprocess
import sys
import threading
import time

from holdout import check_repeats, evaluate

arrived = threading.Semaphore(0)
release = threading.Event()
bdf_arrivals = threading.Semaphore(0)


def replay(stage, expected, fresh=False):
    if '--bdf' not in sys.argv:
        return
    runner = Path(__file__).parent / 'Bdf/bin/Debug/net10.0/Bdf.dll'
    command = ['dotnet', runner, str(expected)]
    if fresh:
        command.append('fresh')
    result = subprocess.run(command, check=True,
                            stdout=subprocess.PIPE, text=True, timeout=6)
    print(f'BDF {stage}: {result.stdout.strip()}', flush=True)
    for _ in range(3 if expected == 200 else 0):
        assert bdf_arrivals.acquire(blocking=False), 'Expected a forwarded request'
    assert not bdf_arrivals.acquire(blocking=False), 'Unexpected request at origin'


class Server(ThreadingHTTPServer):
    # Admit all ten concurrent connections without relying on the OS listen backlog.
    request_queue_size = 32


class Origin(BaseHTTPRequestHandler):
    def do_POST(self):
        assert 'X-Reflex-Workflow' not in self.headers
        assert 'X-Reflex-Visit' not in self.headers
        body = self.rfile.read(int(self.headers['Content-Length']))
        self.send_response(201)
        self.send_header('X-Origin', 'test')
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        if self.path == '/api/appointments/123':
            bdf_arrivals.release()
        if self.path.endswith('/99999') or self.headers.get('X-Test-Hold') == '1':
            arrived.release()
            release.wait(25)
        assert 'X-Reflex-Visit' not in self.headers
        self.send_response(200)
        self.end_headers()
        self.wfile.write(self.path.encode())

    def log_message(self, *args):
        pass


def get(path, visit='A', workflow='customer', hold=False):
    conn = HTTPConnection('127.0.0.1', 8090, timeout=5)
    headers = {} if workflow == 'unknown' else {'X-Reflex-Visit': visit, 'X-Reflex-Workflow': workflow}
    if hold:
        headers['X-Test-Hold'] = '1'
    if workflow != 'unknown':
        headers['Cookie'] = 'booking-visit=' + visit
    conn.request('GET', path, headers=headers)
    response = conn.getresponse()
    result = response.status, response.read()
    conn.close()
    return result


def rates(folder, policy):
    # A fresh proxy for each case starts with empty one-second counters.
    exe = os.path.abspath(sys.argv[1])
    env = dict(os.environ, REFLEX_VISIT_COOKIE='booking-visit', REFLEX_ORIGIN=f'http://127.0.0.1:{origin.server_port}', REFLEX_TRUST_INGRESS='0')
    route = '/api/appointments/1234'
    for mode, key, path, expected in [
        ('observe', 'perIp', '/calendar', 200),
        ('observe', 'perEndpoint', route, 200),
        ('enable', 'perIp', '/calendar', 429),
        ('enable', 'perEndpoint', route, 503),
        ('enable', 'global', '/calendar', 503)
    ]:
        data = json.loads(policy)
        overlap = mode == 'observe' and key == 'perEndpoint'
        data['requestsPerSecond'][key] = 8 if overlap else 1
        name = 'reflex.proposed.json' if mode == 'observe' else 'reflex.json'
        Path(folder, name).write_text(json.dumps(data))
        process = subprocess.Popen([exe, mode], cwd=folder, env=env, stdout=subprocess.PIPE, text=True)
        try:
            for _ in range(100):
                assert process.poll() is None
                try:
                    first = get('/calendar' if overlap else path)[0]
                    break
                except ConnectionRefusedError:
                    time.sleep(.05)
            else:
                raise RuntimeError('Proxy did not start')
            assert first == 200
            if overlap:
                release.clear()
                with ThreadPoolExecutor(8) as pool:
                    try:
                        held = [pool.submit(get, route, v, 'customer', True) for v in 'ABCDEFGH']
                        assert all(arrived.acquire(timeout=3) for _ in held)
                        # The ninth lookup exceeds both the endpoint rate and visit peak.
                        assert get(route, 'A')[0] == 200
                    finally:
                        release.set()
                    assert all(f.result()[0] == 200 for f in held)
            else:
                assert get(path, 'another-visit')[0] == expected
            if key == 'perEndpoint':
                assert get('/calendar')[0] == 200
            if mode == 'enable' and key == 'perIp':
                time.sleep(1.1)
                assert get(path, 'after-window')[0] == 200
        finally:
            process.terminate()
            output, _ = process.communicate(timeout=5)
        assert process.returncode == 0
        if overlap:
            assert 'Would refuse 1 of 11 requests.' in output, output
            assert 'busiest endpoint 9' in output and '1 endpoint (503)' in output
            assert 'Preview concurrency limits: 429: 0, 503: 0.' in output
            continue
        peak = 3 if key == 'perEndpoint' else 2
        total = peak + int(mode == 'enable' and key == 'perIp')
        label = 'Would refuse' if mode == 'observe' else 'Refused'
        assert f'{label} 1 of {total} requests.' in output, output
        assert f'global {peak}/' in output, output
        if mode == 'observe':
            assert 'IP 2/1' in output
            assert 'Preview rate limits: 1 IP' in output
    print('Passed IP, appointment and global rate checks.')


def run(enabled, mode=None, directory=None, trusted=True, trial=False):
    env = dict(os.environ, REFLEX_TRUST_INGRESS='1' if trusted else '0', REFLEX_VISIT_COOKIE='booking-visit',
               REFLEX_ENABLE=str(int(enabled)), REFLEX_PEAKS='fixtures/appointments.peaks',
               REFLEX_ORIGIN=f'http://127.0.0.1:{origin.server_port}')
    command = [os.path.abspath(sys.argv[1])]
    if mode and mode != "auto":
        command.append(mode)
    process = subprocess.Popen(command, env=env, cwd=directory, stdout=subprocess.PIPE, text=True)
    try:
        for _ in range(100):
            assert process.poll() is None
            try:
                assert get('/calendar?q=1') == (200, b'/calendar?q=1')
                break
            except ConnectionRefusedError:
                time.sleep(.05)
        else:
            raise RuntimeError('Proxy did not start')
        if trial == 'repeats':
            return check_repeats(get, arrived, release)
        if trial:
            return evaluate(get, arrived, release)
        lookup = '/api/appointments/'
        if mode == 'auto' and not Path(directory, 'reflex.proposed.json').exists():
            mode = 'learn'
        elif mode == 'auto':
            mode = 'observe'
        if mode == 'learn':
            assert get(lookup+'1', 'private-id', 'unknown')[0] == 200
            # Deterministic peaks from the booking article. Wait for the origin, never a sleep.
            groups = {'customer': [1]*33 + [2]*6 + [5], 'dashboard': [4]*12 + [6]*8}
            if not trusted:
                groups = {'customer': [1]*19 + [2]}
            with ThreadPoolExecutor(6) as pool:
                for group, peaks in groups.items():
                    for index, peak in enumerate(peaks):
                        visit = f'private-{index}'
                        release.clear()
                        try:
                            pending = [pool.submit(get, lookup+'99999', visit, group) for _ in range(peak)]
                            assert all(arrived.acquire(timeout=3) for _ in pending)
                        finally:
                            release.set()
                        assert all(item.result()[0] == 200 for item in pending)
            assert get(lookup+'2', 'private-1')[0] == 200
            return
        conn = HTTPConnection('127.0.0.1', 8090, timeout=5)
        conn.request('POST', '/new-booking', body=b'booking', headers={
            'X-Reflex-Visit': 'A', 'X-Reflex-Workflow': 'customer'})
        response = conn.getresponse()
        assert (response.status, response.getheader('X-Origin'), response.read()) == (201, 'test', b'booking')
        conn.close()
        if not trusted:
            replay(f'{mode} quiet', 200)
        release.clear()
        with ThreadPoolExecutor(10) as pool:
            try:
                held = [pool.submit(get, lookup+'99999', v) for v in 'AABBCCDD']
                assert all(arrived.acquire(timeout=3) for _ in held)
                if not trusted:
                    replay(f'{mode} under pressure', 429 if enabled else 200)
                assert get(lookup+'3')[0] == (429 if enabled else 200)
                assert get(lookup+'3/?view=detail')[0] == (429 if enabled else 200)
                # Same route, same pressure, a new visit can still use a free place.
                assert get(lookup+'4', 'independent')[0] == 200
                assert get(lookup+'3/history')[0] == 200
                assert get(lookup)[0] == 200
                assert get(lookup+'3', 'B', 'dashboard')[0] == (429 if enabled and not trusted else 200)
                held.extend(pool.submit(get, lookup+'99999', v) for v in 'EF')
                assert all(arrived.acquire(timeout=3) for _ in range(2))
                if not trusted:
                    replay(f'{mode} full, busy visit', 429 if enabled else 200)
                    replay(f'{mode} full, fresh visit', 503 if enabled else 200, fresh=True)
                assert get(lookup+'1', 'G')[0] == (503 if enabled else 200)
                assert get('/calendar')[0] == 200
            finally:
                release.set()
            assert all(f.result()[0] == 200 for f in held)
        assert get(lookup+'3')[0] == 200
        if not trusted:
            replay(f'{mode} recovered', 200)
    finally:
        process.terminate()
        output, _ = process.communicate(timeout=5)
        print(output, end='')
        assert process.returncode == 0
        if not trial and mode in ('observe', 'enable'):
            extra = 3 if not trusted and '--bdf' in sys.argv else 0
            count429 = (2 if trusted else 3) + 2 * extra
            kind = 'Actual' if enabled else 'Preview'
            assert f'{kind} concurrency limits: 429: {count429}, 503: {1 + extra}.' in output


with Server(('127.0.0.1', 0), Origin) as origin:
    threading.Thread(target=origin.serve_forever, daemon=True).start()
    os.environ.update(REFLEX_ORIGIN=f'http://127.0.0.1:{origin.server_port}', REFLEX_VISIT_COOKIE='booking-visit')
    route = 'GET /api/appointments/{id}'
    with tempfile.TemporaryDirectory() as folder:
        candidate = Path(folder, 'reflex.proposed.json')
        approved = Path(folder, 'reflex.json')
        run(False, 'learn', folder)
        assert 'private-' not in candidate.read_text() and not approved.exists()
        data = json.loads(candidate.read_text())
        assert data['routes'][route]['groups']['customer'] == dict(samples=40, peakCounts={'1': 33, '2': 6, '5': 1}, usualPeak=2)
        assert data['routes'][route]['groups']['dashboard'] == dict(samples=20, peakCounts={'4': 12, '6': 8}, usualPeak=6)
        assert data['routes'][route]['requests'] > 20
        run(False, 'observe', folder)
        assert subprocess.run([os.path.abspath(sys.argv[1]), 'enable'], cwd=folder, env=dict(os.environ, REFLEX_TRUST_INGRESS='1'), timeout=4).returncode == 2
        data['routes'][route]['groups']['customer']['samples'] = 19
        approved.write_text(json.dumps(data))
        assert subprocess.run([os.path.abspath(sys.argv[1]), 'enable'], cwd=folder, env=dict(os.environ, REFLEX_TRUST_INGRESS='1'), timeout=4).returncode == 2
        approved.write_text(candidate.read_text())
        run(True, 'enable', folder)
        assert approved.read_bytes() == candidate.read_bytes()
        if '--holdout' in sys.argv:
            run(False, 'observe', folder, trial='repeats')
            print('Held-out visits: preview, approved p95, then alternative customer limit')
            assert run(False, 'observe', folder, trial=True) == [200]*8
            assert run(True, 'enable', folder, trial=True) == [200, 200, 200, 429, 200, 503, 429, 429]
            alternative = json.loads(candidate.read_text())
            alternative['routes'][route]['groups']['customer']['usualPeak'] = 3
            approved.write_text(json.dumps(alternative))
            assert run(True, 'enable', folder, trial=True) == [200, 200, 200, 200, 200, 503, 200, 429]
            assert candidate.read_text() != approved.read_text()
    with tempfile.TemporaryDirectory() as folder:
        run(False, 'auto', folder, trusted=False)
        candidate = Path(folder, 'reflex.proposed.json')
        data = json.loads(candidate.read_text())
        assert 'private-' not in candidate.read_text()
        assert 'customer' not in data and 'dashboard' not in data
        assert data['routes'][route]['groups']['all'] == dict(samples=20, peakCounts={'1': 19, '2': 1}, usualPeak=1)
        assert data['routes'][route]['requests'] > 20
        env = dict(os.environ, REFLEX_TRUST_INGRESS='0')
        exe = os.path.abspath(sys.argv[1])
        assert 'approve' in subprocess.check_output([exe, '--help'], text=True)
        run(False, 'auto', folder, trusted=False)
        approved = Path(folder, 'reflex.json')
        assert not approved.exists()
        subprocess.run([exe, 'approve'], cwd=folder, env=env, check=True)
        assert approved.read_bytes() == candidate.read_bytes()
        original = approved.read_bytes()
        candidate.write_text('{')
        assert subprocess.run([exe, 'approve'], cwd=folder, env=env).returncode == 2
        assert approved.read_bytes() == original
        candidate.write_bytes(original)
        subprocess.run([exe, 'approve'], cwd=folder, env=env, check=True)
        assert Path(folder, 'reflex.json.previous').read_bytes() == original
        # An empty calibration cannot destroy either file.
        process = subprocess.Popen([exe, 'learn', '--fresh'], cwd=folder, env=env, stdout=subprocess.PIPE, text=True)
        try:
            for _ in range(100):
                try:
                    get('/calendar')
                    break
                except ConnectionRefusedError:
                    time.sleep(.05)
            else:
                raise RuntimeError('Learning proxy did not start')
        finally:
            process.terminate()
            out, _ = process.communicate(timeout=5)
        assert 'No policy changed' in out
        assert candidate.read_bytes() == approved.read_bytes() == original
        run(True, 'enable', folder, trusted=False)
        assert data['requestsPerSecond'] == {'perIp': 60, 'perEndpoint': 120, 'global': 300}
        rates(folder, original)
    origin.shutdown()
print('Passed native forwarding, shadow, active, dashboard and recovery checks.')
