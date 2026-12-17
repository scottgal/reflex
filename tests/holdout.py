"""Evaluate labelled, synthetic appointment lookups independently of the training visits."""
from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import time


def evaluate(get, arrived, release):
    # Only the workflow and a new opaque visit key reach Reflex. Keep intent in the harness.
    rows = json.loads(Path(__file__).with_suffix('.json').read_text())
    outcomes = []
    retry = []
    path = '/api/appointments/'
    with ThreadPoolExecutor(10) as pool:
        for i, row in enumerate(rows):
            visit = f'trial-{i}'
            group = row['workflow']
            held = [(visit, group)] * row['own']
            held.extend((f'background-{i}-{n}', 'customer') for n in range(row['others']))
            release.clear()
            try:
                work = [pool.submit(get, path+'99999', key, kind) for key, kind in held]
                assert all(arrived.acquire(timeout=3) for _ in work)
                target = path+str(1000+i)
                status, body = get(target, visit, group)
                assert status in (200, 429, 503), row['name']
                if status == 200:
                    assert body == target.encode()
                elif row['expected'] == 'serve':
                    retry.append((target, visit, group))
                outcomes.append(status)
            finally:
                release.set()
            assert all(job.result()[0] == 200 for job in work)

    # One retry for each interrupted legitimate lookup after all pressure clears.
    if retry:
        time.sleep(1)
        for target, visit, group in retry:
            assert get(target, visit, group) == (200, target.encode())

    ordinary = [s for r, s in zip(rows, outcomes) if r['expected'] == 'serve']
    excess = [s for r, s in zip(rows, outcomes) if r['expected'] == 'defer']
    print(f'Legitimate first try {ordinary.count(200)}/{len(ordinary)}, '
          f'429={ordinary.count(429)}, 503={ordinary.count(503)}, recovered={len(retry)}. '
          f'Redundant lookups deferred {excess.count(429)}/{len(excess)}.')
    return outcomes


def check_repeats(get, arrived, release):
    """Test-only signal. Hold eight lookups open including two from the measured visit."""
    target = '/api/appointments/41'
    # (purpose, first active path, intended outcome). Intent never reaches the proxy.
    cases = [
        ('compare another time', '/api/appointments/42', 'serve'),
        ('redundant refresh', target, 'defer'),
        ('second tab opens the same appointment', target, 'serve'),
    ]
    hits = []
    with ThreadPoolExecutor(8) as pool:
        for i, (purpose, first, expected) in enumerate(cases):
            visit = f'repeat-{i}'
            active = [(visit, first), (visit, '/api/appointments/43')]
            active.extend((f'other-{n}', target) for n in range(6))
            release.clear()
            try:
                pending = [pool.submit(get, path, key, 'customer', True) for key, path in active]
                assert all(arrived.acquire(timeout=3) for _ in pending)
                repeat = (visit, target) in active
                assert get(target, visit) == (200, target.encode())
                if repeat:
                    hits.append(expected)
                print(f'{purpose}: same visit and target={repeat}, expected={expected}')
            finally:
                release.set()
            assert all(job.result()[0] == 200 for job in pending)
    assert hits == ['defer', 'serve']
