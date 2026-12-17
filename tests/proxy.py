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

arrived = threading.Semaphore(0)
release = threading.Event()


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
        if self.path.endswith('/wait'):
            arrived.release()
            release.wait(10)
        assert 'X-Reflex-Visit' not in self.headers
        self.send_response(200)
        self.end_headers()
        self.wfile.write(self.path.encode())

    def log_message(self, *args):
        pass


def get(path, visit='A', workflow='customer'):
    conn = HTTPConnection('127.0.0.1', 8090, timeout=5)
    headers = {'X-Reflex-Visit': visit, 'X-Reflex-Workflow': workflow}
    if workflow != 'unknown':
        headers['Cookie'] = 'booking-visit=' + visit
    conn.request('GET', path, headers=headers)
    response = conn.getresponse()
    result = response.status, response.read()
    conn.close()
    return result


def run(enabled, mode=None, directory=None, trusted=True):
    env = dict(os.environ, REFLEX_TRUST_INGRESS='1' if trusted else '0', REFLEX_VISIT_COOKIE='booking-visit',
               REFLEX_ENABLE=str(int(enabled)), REFLEX_PEAKS='fixtures/appointments.peaks',
               REFLEX_ORIGIN=f'http://127.0.0.1:{origin.server_port}')
    command = [os.path.abspath(sys.argv[1])]
    if mode:
        command.append(mode)
    process = subprocess.Popen(command, env=env, cwd=directory)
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
        lookup = '/api/appointments/'
        if mode == 'learn':
            assert get(lookup+'1', 'private-id', 'unknown')[0] == 200
            for n in range(20):
                for group in ('customer', 'dashboard'):
                    assert get(lookup+'1', f'private-{n}', group)[0] == 200
            assert get(lookup+'2', 'private-1')[0] == 200
            release.clear()
            with ThreadPoolExecutor(2) as pool:
                try:
                    pending = [pool.submit(get, lookup+'wait', 'private-1') for _ in range(2)]
                    assert all(arrived.acquire(timeout=3) for _ in pending)
                finally:
                    release.set()
                assert all(item.result()[0] == 200 for item in pending)
            return
        conn = HTTPConnection('127.0.0.1', 8090, timeout=5)
        conn.request('POST', lookup+'3', body=b'booking', headers={
            'X-Reflex-Visit': 'A', 'X-Reflex-Workflow': 'customer'})
        response = conn.getresponse()
        assert (response.status, response.getheader('X-Origin'), response.read()) == (201, 'test', b'booking')
        conn.close()
        release.clear()
        with ThreadPoolExecutor(10) as pool:
            try:
                held = [pool.submit(get, lookup+'wait', v) for v in 'AABBCCDD']
                assert all(arrived.acquire(timeout=3) for _ in held)
                assert get(lookup+'3')[0] == (429 if enabled else 200)
                assert get(lookup+'3/?view=detail')[0] == (429 if enabled else 200)
                assert get(lookup+'3/history')[0] == 200
                assert get(lookup)[0] == 200
                assert get(lookup+'3', 'B', 'dashboard')[0] == (429 if enabled and not trusted else 200)
                held.extend(pool.submit(get, lookup+'wait', v) for v in 'EF')
                assert all(arrived.acquire(timeout=3) for _ in range(2))
                assert get(lookup+'1', 'G')[0] == (503 if enabled else 200)
                assert get('/calendar')[0] == 200
            finally:
                release.set()
            assert all(f.result()[0] == 200 for f in held)
        assert get(lookup+'3')[0] == 200
    finally:
        process.terminate()
        assert process.wait(timeout=5) == 0


with Server(('127.0.0.1', 0), Origin) as origin:
    threading.Thread(target=origin.serve_forever, daemon=True).start()
    run(False)
    run(True)
    with tempfile.TemporaryDirectory() as folder:
        candidate = Path(folder, 'reflex.proposed.json')
        approved = Path(folder, 'reflex.json')
        run(False, 'learn', folder)
        assert 'private-' not in candidate.read_text() and not approved.exists()
        data = json.loads(candidate.read_text())
        assert data['customer'] == dict(visits=20, peakCounts={'1': 19, '2': 1}, usualPeak=1)
        assert data['dashboard']['visits'] == 20 and data['unlabelledRequests'] == 1
        run(False, 'observe', folder)
        assert subprocess.run([os.path.abspath(sys.argv[1]), 'enable'], cwd=folder, env=dict(os.environ, REFLEX_TRUST_INGRESS='1'), timeout=4).returncode == 2
        data['customer']['visits'] = 19
        approved.write_text(json.dumps(data))
        assert subprocess.run([os.path.abspath(sys.argv[1]), 'enable'], cwd=folder, env=dict(os.environ, REFLEX_TRUST_INGRESS='1'), timeout=4).returncode == 2
        approved.write_text(candidate.read_text())
        run(True, 'enable', folder)
        assert approved.read_bytes() == candidate.read_bytes()
    with tempfile.TemporaryDirectory() as folder:
        run(False, 'learn', folder, trusted=False)
        candidate = Path(folder, 'reflex.proposed.json')
        data = json.loads(candidate.read_text())
        assert 'private-' not in candidate.read_text()
        assert 'customer' not in data and 'dashboard' not in data
        assert data['unclassified'] == dict(visits=20, peakCounts={'1': 19, '2': 1}, usualPeak=1)
        assert data['unlabelledRequests'] == 1
        Path(folder, 'reflex.json').write_text(candidate.read_text())
        run(False, 'observe', folder, trusted=False)
        run(True, 'enable', folder, trusted=False)
    origin.shutdown()
print('Passed native forwarding, shadow, active, dashboard and recovery checks.')
