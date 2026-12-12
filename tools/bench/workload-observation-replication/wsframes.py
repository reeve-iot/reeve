#!/usr/bin/env python3
import json, struct, sys, collections, statistics

path, client_ep = sys.argv[1], sys.argv[2]

def packets(path):
    with open(path, 'rb') as f:
        gh = f.read(24)
        magic = struct.unpack('<I', gh[:4])[0]
        endian = '<' if magic in (0xa1b2c3d4, 0xa1b23c4d) else '>'
        nano = magic in (0xa1b23c4d, 0x4d3cb2a1)
        linktype = struct.unpack(endian + 'I', gh[20:24])[0]
        while True:
            rh = f.read(16)
            if len(rh) < 16:
                return
            ts_s, ts_u, incl, _ = struct.unpack(endian + 'IIII', rh)
            data = f.read(incl)
            yield ts_s + ts_u / (1e9 if nano else 1e6), linktype, data

def link_payload(lt, d):
    if lt == 276:
        return struct.unpack('>H', d[0:2])[0], d[20:]
    if lt == 113:
        return struct.unpack('>H', d[14:16])[0], d[16:]
    if lt == 1:
        return struct.unpack('>H', d[12:14])[0], d[14:]
    raise SystemExit(f'linktype {lt}')

def tcp_part(proto, ip):
    if proto == 0x0800:
        ihl = (ip[0] & 0x0f) * 4
        if ip[9] != 6: return None
        total = struct.unpack('>H', ip[2:4])[0]
        return ip[ihl:total]
    if proto == 0x86dd:
        if ip[6] != 6: return None
        plen = struct.unpack('>H', ip[4:6])[0]
        return ip[40:40 + plen]
    return None

def ip_endpoints(proto, ip):
    if proto == 0x0800:
        return '.'.join(map(str, ip[12:16])), '.'.join(map(str, ip[16:20]))
    return 'v6', 'v6'

def tcp_segments():
    for ts, lt, d in packets(path):
        proto, ip = link_payload(lt, d)
        tcp = tcp_part(proto, ip)
        if tcp is None: continue
        sport, dport, seq = struct.unpack('>HHI', tcp[:8])
        src, dst = ip_endpoints(proto, ip)
        off = (tcp[12] >> 4) * 4
        payload = tcp[off:]
        if payload:
            yield ts, f'{src}:{sport}', f'{dst}:{dport}', seq, payload

streams = {'up': {}, 'down': {}}
if client_ep == 'list':
    flows = collections.defaultdict(lambda: [0, 0, None, None])
    for ts, s_, d_, seq, payload in tcp_segments():
        k = (s_, d_) if d_.endswith(':8080') else (d_, s_)
        f = flows[k]; f[0] += 1 if s_ == k[0] else 0; f[1] += len(payload)
        f[2] = f[2] or ts; f[3] = ts
    for k, f in sorted(flows.items(), key=lambda kv: -kv[1][1])[:15]:
        print(k[0], '->', k[1], f'bytes={f[1]} span={f[3]-f[2]:.0f}s')
    raise SystemExit
for ts, sport, dport, seq, payload in tcp_segments():
    key = 'up' if sport == client_ep else 'down' if dport == client_ep else None
    if key and seq not in streams[key]:
        streams[key][seq] = (ts, payload)

def reassemble(segs):
    if not segs: return
    seqs = sorted(segs, key=lambda s: (s - min(segs)) & 0xffffffff)
    expect = None
    for s in seqs:
        ts, p = segs[s]
        if expect is not None and s != expect:
            rel = (expect - s) & 0xffffffff
            if rel < len(p):
                p = p[rel:]
            elif rel < 0x80000000:
                continue
            else:
                yield ts, None
        yield ts, p
        expect = (s + len(segs[s][1])) & 0xffffffff

NEED_MORE = 'need-more'
RESYNC = 'resync'

def extended_length(buf, ln):
    if ln == 126:
        if len(buf) < 4: return NEED_MORE
        return struct.unpack('>H', buf[2:4])[0], 4
    if ln == 127:
        if len(buf) < 10: return NEED_MORE
        return struct.unpack('>Q', buf[2:10])[0], 10
    return ln, 2

def read_mask(buf, has_mask, i):
    if not has_mask: return None, i
    if len(buf) < i + 4: return NEED_MORE
    return bytes(buf[i:i + 4]), i + 4

def read_frame(buf, masked, synced):
    if len(buf) < 2: return NEED_MORE
    b0, b1 = buf[0], buf[1]
    op = b0 & 0x0f; fin = b0 & 0x80; has_mask = b1 & 0x80
    if not synced:
        if op not in (0, 1, 2, 8, 9, 10) or bool(has_mask) != masked or (b0 & 0x70):
            del buf[0]; return RESYNC
    length = extended_length(buf, b1 & 0x7f)
    if length is NEED_MORE: return NEED_MORE
    ln, i = length
    masking = read_mask(buf, has_mask, i)
    if masking is NEED_MORE: return NEED_MORE
    mk, i = masking
    if len(buf) < i + ln: return NEED_MORE
    body = bytes(buf[i:i + ln]); hdr = i
    del buf[:i + ln]
    if mk:
        body = bytes(c ^ mk[j % 4] for j, c in enumerate(body))
    return op, fin, hdr, ln, body

def decode_envelope(raw):
    try:
        return json.loads(raw), True
    except Exception:
        return None, False

class WsState:
    def __init__(self):
        self.buf = bytearray(); self.ts_last = None; self.frag = None; self.synced = False

    def reset(self):
        self.buf.clear(); self.frag = None; self.synced = False

    def consume(self, frame):
        op, fin, hdr, ln, body = frame
        if op in (1, 2):
            self.frag = (op, bytearray(body), hdr)
        elif op == 0 and self.frag is not None:
            self.frag[1].extend(body)
        else:
            if self.synced or op in (8, 9, 10):
                yield self.ts_last, {9: 'ws-ping', 10: 'ws-pong', 8: 'ws-close'}.get(op, 'ws-cont'), hdr + ln, None
            return
        if fin and self.frag is not None:
            yield from self.complete()

    def complete(self):
        raw = bytes(self.frag[1]); frag_hdr = self.frag[2]; self.frag = None
        env, parsed = decode_envelope(raw)
        if not parsed:
            if self.synced:
                yield self.ts_last, 'unparsed', len(raw) + frag_hdr, None
            return
        self.synced = True
        t = env.get('type'); dk = env.get('dataKind')
        label = f'{t}' + (f':{dk}' if dk else '')
        yield self.ts_last, label, len(raw) + frag_hdr, env

def ws_messages(chunks, masked):
    state = WsState()
    for ts, p in chunks:
        if p is None:
            state.reset(); continue
        state.buf += p; state.ts_last = ts
        while True:
            frame = read_frame(state.buf, masked, state.synced)
            if frame is NEED_MORE: break
            if frame is RESYNC: continue
            yield from state.consume(frame)

report = {}
for direction, masked in (('up', True), ('down', False)):
    msgs = list(ws_messages(reassemble(streams[direction]), masked))
    report[direction] = msgs

def summarize(msgs, title):
    if not msgs:
        print(f'\n== {title}: no messages'); return
    t0, t1 = msgs[0][0], msgs[-1][0]; span = max(t1 - t0, 1e-9)
    by = collections.defaultdict(list)
    for ts, label, size, _ in msgs:
        by[label].append((ts, size))
    tot_n = len(msgs); tot_b = sum(m[2] for m in msgs)
    print(f'\n== {title}: {tot_n} msgs, {tot_b} bytes over {span/60:.1f} min '
          f'-> {tot_n/span*60:.1f} msg/min, {tot_b/span:.1f} B/s')
    print(f'{"label":58} {"n":>6} {"/min":>7} {"avg B":>7} {"p50":>6} {"p95":>6} {"max":>7} {"bytes":>9}')
    for label, xs in sorted(by.items(), key=lambda kv: -sum(s for _, s in kv[1])):
        sizes = sorted(s for _, s in xs)
        p95 = sizes[min(len(sizes) - 1, int(len(sizes) * .95))]
        print(f'{label[:58]:58} {len(xs):6} {len(xs)/span*60:7.2f} {sum(sizes)/len(sizes):7.0f} '
              f'{statistics.median(sizes):6.0f} {p95:6} {sizes[-1]:7} {sum(sizes):9}')
    for w in (1, 10):
        best_n = best_b = 0; j = 0; run_b = 0
        for i, (ts, _, size, _) in enumerate(msgs):
            run_b += size
            while msgs[j][0] < ts - w:
                run_b -= msgs[j][2]; j += 1
            best_n = max(best_n, i - j + 1); best_b = max(best_b, run_b)
        print(f'peak {w:>2}s window: {best_n} msgs, {best_b} bytes')

summarize(report['up'], 'adapter -> host')
summarize(report['down'], 'host -> adapter')

if len(sys.argv) > 3:
    with open(sys.argv[3], 'w') as out:
        for d in ('up', 'down'):
            for ts, label, size, env in report[d]:
                out.write(json.dumps({'dir': d, 'ts': ts, 'label': label, 'size': size,
                                      'env': env if size < 20000 else {'type': env.get('type') if env else None}}) + '\n')
