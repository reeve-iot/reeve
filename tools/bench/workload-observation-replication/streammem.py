#!/usr/bin/env python3
import json, socket, sys, uuid

jsonl, port = sys.argv[1], int(sys.argv[2])
kinds = set(sys.argv[3].split(',')) if len(sys.argv) > 3 and sys.argv[3] != '*' else None

sock = socket.create_connection(('127.0.0.1', port)); rf = sock.makefile('rb')

def cmd(*args):
    out = [b'*%d\r\n' % len(args)]
    for a in args:
        a = a if isinstance(a, bytes) else str(a).encode()
        out.append(b'$%d\r\n%s\r\n' % (len(a), a))
    sock.sendall(b''.join(out))
    return read()

def read():
    line = rf.readline()
    t, rest = line[:1], line[1:-2]
    if t in (b'+', b'-'): return rest.decode()
    if t == b':': return int(rest)
    if t == b'$':
        n = int(rest)
        if n < 0: return None
        v = rf.read(n + 2)[:-2]; return v
    if t == b'*':
        return [read() for _ in range(int(rest))]
    raise RuntimeError(line)

key = 'bench:frames:replay'
cmd('DEL', key)
producer = 'reeve-backend-1-' + uuid.uuid4().hex
session = str(uuid.uuid4())
n = payload_bytes = 0
seq = 0
for line in open(jsonl):
    r = json.loads(line)
    if r['dir'] != 'up' or r['env'] is None: continue
    env = r['env']
    if env.get('type') not in ('data', 'snapshot'): continue
    if kinds is not None and (env.get('dataKind') or env.get('type')) not in kinds: continue
    raw = json.dumps(env, separators=(',', ':')).encode()
    seq += 1
    cmd('XADD', key, '*', 'p', producer, 's', session, 'q', seq, 't', env.get('type'), 'k', env.get('dataKind') or '',
        'm', env.get('messageId'), 'r', int(r['ts'] * 1000), 'f', raw)
    n += 1; payload_bytes += len(raw)

usage = cmd('MEMORY', 'USAGE', key, 'SAMPLES', '0')
print(f'entries={n} raw_envelope_bytes={payload_bytes} memory_usage={usage} '
      f'per_entry={usage / max(n, 1):.0f}B overhead_ratio={usage / max(payload_bytes, 1):.2f}')
