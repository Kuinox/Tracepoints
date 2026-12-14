"""Exercise the installed tool and receive OTLP/HTTP JSON on loopback only."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import threading
from http.server import BaseHTTPRequestHandler, HTTPServer

import pyarrow.parquet as pq

root = Path(sys.argv[1])
app = root / 'app' / 'SimDemo.dll'
tool = root / 'tools' / ('tp.exe' if os.name == 'nt' else 'tp')
original = hashlib.sha256(app.read_bytes()).digest()
requests = []


class Receiver(BaseHTTPRequestHandler):
    status = 200

    def do_POST(self):
        data = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        requests.append((self.path, self.headers, data))
        self.send_response(self.status)
        self.send_header('Content-Type', 'application/json')
        self.end_headers()
        self.wfile.write(b'{}')

    def log_message(self, *args):
        pass


def run(*args, expected=0, **env):
    clean = {k: v for k, v in os.environ.items() if not k.startswith(('TP_', 'OTEL_'))}
    result = subprocess.run([tool, *args], env={**clean, **env}, text=True,
                            capture_output=True, timeout=30)
    assert result.returncode == expected, (result.stdout, result.stderr)
    return result


quick = ['run', '--spec', 'samples/position.yaml', app, '--', '3']
result = run(*quick)
events = [json.loads(line) for line in result.stderr.splitlines()]
assert [e['captures']['body'] for e in events] == ['alpha', 'beta', 'alpha']
assert 'moves=3' in result.stdout and events[0]['captures']['value'] == 0.08405323295577116
assert not list(app.parent.glob('Tracepoints*'))
run('weave', '--spec', 'samples/position.yaml', '--app', app.parent, '--out', app.parent / 'nested', expected=2)
run('weave', '--spec', 'samples/position.yaml', '--app', app.parent, '--out', root / 'traced', expected=2)
run('check', '--spec', 'missing.yaml', app.parent, expected=2)
run('check', '--specc', 'samples/position.yaml', app.parent, expected=2)
assert hashlib.sha256(app.read_bytes()).digest() == original
print('  pass  installed tool: run, argument forwarding, original DLL, diagnostic exits')

# One call, two distinct stloc instructions (initialization + loop), one return.
methods = ['run', '--spec', 'samples/methods.yaml', app, '--', '3']
assert 'xSum' in run('find', app.parent, 'xSum').stdout
run('check', '--spec', 'samples/methods.yaml', app.parent)
result = run(*methods, TP_SINK='console,parquet', TP_OUT=str(root / 'locals'))
points = [json.loads(line) for line in result.stderr.splitlines() if line.startswith('{')]
assert [p['trace'] for p in points] == ['started'] + ['running_total'] * 4 + ['finished']
assert points[0]['captures'] == {'steps': 3}
total = 0
for i, point in enumerate(points[1:-1]):
    if i:
        total += events[i-1]['captures']['value']
    assert point['captures'] == {'steps': 3, 'value': total}
assert points[-1]['captures'] == {'moves': 3, 'total': total}
assert pq.read_table(next((root / 'locals').glob('run-*/running_total'))).num_rows == 4
spec = root / 'locals.yaml'
spec.write_text('''assembly: SimDemo
traces:
  hit: {method: World.Run}
  body: {method: World.Run, local: body, capture: {name: value.Name}}
''')
run('weave', '--spec', spec, '--app', app.parent, '--out', root / 'local-app')
run_dir = root / 'local-data'
subprocess.run(['dotnet', root / 'local-app' / app.name, '3'], check=True, capture_output=True,
               env={**os.environ, 'TP_SINK': 'parquet', 'TP_OUT': str(run_dir)})
assert pq.read_table(next(run_dir.glob('run-*/hit'))).to_pylist() == [{'seq': 1, 'thread': 1}]
assert pq.read_table(next(run_dir.glob('run-*/body')))['name'].to_pylist() == ['alpha', 'beta', 'alpha']
spec.write_text('assembly: SimDemo\ntraces:\n  bad: {method: World.Run, local: missing}\n')
assert 'xSum' in run('check', '--spec', spec, app.parent, expected=2).stdout
no_symbols = root / 'no-symbols'
no_symbols.mkdir()
(no_symbols / app.name).write_bytes(app.read_bytes())
assert 'portable PDB' in run('check', '--spec', 'samples/methods.yaml', no_symbols, expected=2).stdout
print('  pass  method entry, arguments, local stores, member paths, result, missing symbols')

with HTTPServer(('127.0.0.1', 0), Receiver) as server:
    threading.Thread(target=server.serve_forever, daemon=True).start()
    endpoint = f'http://127.0.0.1:{server.server_port}'
    settings = dict(TP_SINK='otel,parquet', OTEL_SERVICE_NAME='test-demo',
                    OTEL_EXPORTER_OTLP_ENDPOINT=endpoint, OTEL_EXPORTER_OTLP_HEADERS='X-Test=demo%20value')
    run('run', '--spec', 'samples/sim.tp.yaml', app, '--', '300', TP_OUT=str(root / 'dual'), **settings)
    assert len(requests) >= 3
    records = []
    for path, headers, payload in requests:
        assert path == '/v1/logs' and headers['Content-Type'] == 'application/json'
        assert headers['X-Test'] == 'demo value'
        resource, = payload['resourceLogs']
        assert resource['resource']['attributes'] == [{'key': 'service.name', 'value': {'stringValue': 'test-demo'}}]
        batch = resource['scopeLogs'][0]['logRecords']
        assert 1 <= len(batch) <= 256
        records.extend(batch)
    rows = pq.read_table(next((root / 'dual').glob('run-*/position'))).to_pylist()
    positions = [r for r in records if r['eventName'] == 'position']
    assert len(positions) == len(rows) == 300
    for record, row in zip(positions, rows):
        attrs = {a['key']: a['value'] for a in record['attributes']}
        assert attrs['tp.seq']['intValue'] == str(row['seq'])
        assert attrs['value']['doubleValue'] == row['value']
        assert attrs['body']['stringValue'] == row['body']
        assert int(record['timeUnixNano']) > 0
    contact = next(r for r in records if r['eventName'] == 'contact')
    attrs = {a['key']: a['value'] for a in contact['attributes']}
    assert 'Note' not in attrs and attrs['Material']['stringValue'] in ('Rock', 'Ice')
    print(f'  pass  {len(records)} OTLP records; all 300 positions match Parquet')
    Receiver.status = 503
    result = run(*quick, TP_OUT=str(root / 'offline'), OTEL_EXPORTER_OTLP_LOGS_ENDPOINT=endpoint + '/custom', **settings)
    assert requests[-1][0] == '/custom' and 'HTTP 503' in result.stderr
    assert pq.read_table(next((root / 'offline').glob('run-*/position'))).num_rows == 3
    server.shutdown()
    print('  pass  exporter failure leaves application and Parquet running')
