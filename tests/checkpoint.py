"""Kill a native proxy after its first periodic checkpoint and resume without any JSON."""
from http.client import HTTPConnection
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time


class Origin(BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200)
        self.send_header('Content-Type', 'application/json')
        self.end_headers()

    def log_message(self, *args):
        pass


exe = str(Path(sys.argv[1]).resolve())
with tempfile.TemporaryDirectory() as folder, ThreadingHTTPServer(('127.0.0.1', 0), Origin) as site:
    threading.Thread(target=site.serve_forever, daemon=True).start()
    root = Path(folder)
    db = root / 'state' / 'reflex.db'
    env = {k: v for k, v in os.environ.items() if not k.startswith('REFLEX_')}
    env.update(REFLEX_STATE_DIR=str(db.parent), REFLEX_ORIGIN=f'http://127.0.0.1:{site.server_port}',
               REFLEX_VISIT_COOKIE='visit')
    for i in range(2):
        with subprocess.Popen([exe, 'learn'], cwd=root, env=env) as proc:
            try:
                for visit in range(10*i, 10*i + 11):
                    for attempt in range(100):
                        assert proc.poll() is None
                        conn = HTTPConnection('127.0.0.1', 8090, timeout=4)
                        try:
                            conn.request('GET', '/status', headers={'Cookie': f'visit=sample-private-{visit}'})
                            assert conn.getresponse().status == 200
                            break
                        except ConnectionRefusedError:
                            time.sleep(.05)
                        finally:
                            conn.close()
                    else:
                        raise AssertionError('proxy did not start')
                deadline = time.monotonic() + 40
                with sqlite3.connect(db) as sql:
                    while time.monotonic() < deadline:
                        if sql.execute('SELECT sum(requests) FROM history').fetchone()[0] == 11*(i+1):
                            break
                        assert proc.poll() is None
                        time.sleep(.2)
                    else:
                        raise AssertionError('checkpoint timeout')
                sql.close()
            finally:
                proc.kill()
    assert not list(root.glob('*.json'))
    assert b'sample-private-' not in db.read_bytes()
    with sqlite3.connect(db) as sql:
        route = json.loads(sql.execute('SELECT snapshot FROM checkpoints').fetchone()[0])['Routes'][0]
        assert route['Requests'] == 22
        group = route['Groups']['all']
        assert len(group['Peaks']) == 21 and group['Samples'] == 22
        assert group['P95'] == 1
    sql.close()
    print('Recovered across forced stops. 22 bursts, 21 distinct visits, no policy files.')
