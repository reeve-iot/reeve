#!/usr/bin/env python3
import multiprocessing as mp, os, re, socket, sys, threading, time, statistics, json, subprocess, tempfile, uuid

BOUND = 1.5

HOST, PORT = '127.0.0.1', int(os.environ.get('PORT', '56379'))
ENTRY_OVERHEAD = 200
REPLY_CAP = 1 << 20
ROLE_GRACE = 120
STDERR_KEPT = 4000
OWN_PREFIXES = ('bench:obs:', 'reeve:workload:obs:')
COLD_START = {'ColdStart'}
SLOW_GAPS = {'ColdStart', 'SequenceJump', 'ChainBroken', 'TrimmedPast', 'ReaderOverflow'}

class Resp:
    def __init__(self):
        self.s = socket.create_connection((HOST, PORT)); self.s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.f = self.s.makefile('rb')
    def send(self, cmds):
        out = []
        for args in cmds:
            out.append(b'*%d\r\n' % len(args))
            for a in args:
                a = a if isinstance(a, bytes) else str(a).encode()
                out.append(b'$%d\r\n%s\r\n' % (len(a), a))
        self.s.sendall(b''.join(out))
        return [self.read() for _ in cmds]
    def read(self):
        line = self.f.readline(); t, rest = line[:1], line[1:-2]
        if t == b'+': return rest.decode()
        if t == b'-': raise RuntimeError(rest.decode())
        if t == b':': return int(rest)
        if t == b'$':
            n = int(rest); return None if n < 0 else self.f.read(n + 2)[:-2]
        if t == b'*':
            n = int(rest); return None if n < 0 else [self.read() for _ in range(n)]
        raise RuntimeError(line)

def key(i): return f'bench:obs:{{inst{i}}}:sess'

def payload_of(size):
    return b'{"k":"' + b'a' * max(size - 8, 1) + b'"}'

def xadd_batch(r, i, n, seq, payload):
    cmds = []
    for _ in range(n):
        seq += 1
        cmds.append(('XADD', key(i), '*', 'q', seq, 'k', 'k', 'm', seq, 'r', int(time.time() * 1000), 'f', payload))
    st = time.perf_counter(); ids = r.send(cmds)
    return seq, ids, (time.perf_counter() - st) * 1000

def trim_to_budget(r, i, ring, held, budget_bytes, acct):
    cut = None
    while held > budget_bytes and ring:
        cut = ring.pop(0); held -= acct
    r.send([('XTRIM', key(i), 'MINID', '~', cut)])
    return held

def writer(i, rate, size, seconds, batch_ms, budget_bytes, q):
    r = Resp(); payload = payload_of(size); acct = len(payload) + ENTRY_OVERHEAD
    ring = []; held = 0; lat = []; seq = 0; t0 = time.time(); next_t = t0; owed = 0.0
    while time.time() - t0 < seconds:
        owed += rate * batch_ms / 1000; n = int(owed); owed -= n
        if n:
            seq, ids, elapsed = xadd_batch(r, i, n, seq, payload)
            lat.append(elapsed)
            for eid in ids:
                ring.append(eid); held += acct
            if held > budget_bytes:
                held = trim_to_budget(r, i, ring, held, budget_bytes, acct)
        next_t += batch_ms / 1000
        time.sleep(max(0, next_t - time.time()))
    lat.sort()
    q.put(('writer', i, seq, lat[len(lat) // 2] if lat else 0, lat[int(len(lat) * .99)] if lat else 0))

def absorb_entries(k, entries, last_q, lags, now):
    seen = missed = 0
    for eid, fields in entries:
        seen += 1
        qv = int(fields[fields.index(b'q') + 1]); ts = int(fields[fields.index(b'r') + 1])
        if last_q[k] is not None and qv != last_q[k] + 1: missed += 1
        last_q[k] = qv; lags.append(now - ts)
    return seen, missed

def reader(n_instances, size, seconds, poll_ms, q):
    r = Resp(); start = f'{int(time.time() * 1000)}-0'
    last = {key(i): start for i in range(n_instances)}; last_q = {key(i): None for i in range(n_instances)}
    count = max(1, REPLY_CAP // (size + ENTRY_OVERHEAD))
    lags = []; got = 0; gaps = 0; t0 = time.time()
    while time.time() - t0 < seconds:
        keys = list(last)
        replies = r.send([('XREAD', 'COUNT', count, 'STREAMS', k, last[k]) for k in keys])
        now = time.time() * 1000; full = False
        for k, rep in zip(keys, replies):
            if not rep: continue
            entries = rep[0][1]
            seen, missed = absorb_entries(k, entries, last_q, lags, now)
            got += seen; gaps += missed
            last[k] = entries[-1][0]; full = full or len(entries) >= count
        if not full: time.sleep(poll_ms / 1000)
    lags.sort()
    q.put(('reader', got, gaps, lags[len(lags) // 2] if lags else None, lags[int(len(lags) * .99)] if lags else None))

def info(r, section):
    raw = r.send([('INFO', section)])[0].decode()
    fields = {}
    for line in raw.split('\r\n'):
        if ':' in line:
            key, value = line.split(':', 1)
            fields[key] = value
    return fields

def admin_resp():
    if PORT == 6379 and os.environ.get('OBS_BENCH_FLUSH_OK') != '1':
        raise SystemExit('Refusing to touch 127.0.0.1:6379, the standard Redis port, because this script FLUSHALLs. '
                         'Set PORT to a throwaway Redis, or OBS_BENCH_FLUSH_OK=1 to lose whatever is in that one.')
    return Resp()

def flushall(admin):
    if os.environ.get('OBS_BENCH_FLUSH_OK') != '1':
        cursor, seen, foreign = '0', 0, []
        while True:
            cursor, keys = admin.send([('SCAN', cursor, 'COUNT', 500)])[0]
            cursor = cursor.decode()
            seen += len(keys)
            foreign += [k.decode('utf-8', 'replace') for k in keys
                        if not k.decode('utf-8', 'replace').startswith(OWN_PREFIXES)]
            if cursor == '0' or seen >= 20000 or len(foreign) >= 5: break
        if foreign:
            raise SystemExit(f'Refusing to FLUSHALL 127.0.0.1:{PORT}: it holds keys this bench does not own, such as '
                             f'{", ".join(sorted(foreign)[:5])}. Point PORT at a throwaway Redis, or set '
                             'OBS_BENCH_FLUSH_OK=1 to lose them.')
    admin.send([('FLUSHALL',)])
    time.sleep(0.5)

def run(instances, rate, size, seconds, readers=2, poll_ms=250, batch_ms=20, budget_mib=8,
        engine='synthetic', dotnet=None, lag_ms=0, consumer_delay_ms=0, dispatch_ms=0, options=None,
        checkpoint_bytes=None, checkpoint_seconds=None):
    if engine == 'real':
        return run_real(instances, rate, size, seconds, readers, poll_ms, budget_mib, dotnet, lag_ms,
                        consumer_delay_ms, dispatch_ms, options, checkpoint_bytes, checkpoint_seconds)
    admin = admin_resp(); flushall(admin)
    c0 = info(admin, 'cpu'); m_base = int(info(admin, 'memory')['used_memory']); v = info(admin, 'server')['redis_version']
    q = mp.Queue(); procs = []
    for i in range(instances):
        procs.append(mp.Process(target=writer, args=(i, rate, size, seconds, batch_ms, budget_mib * 2**20, q)))
    for _ in range(readers):
        procs.append(mp.Process(target=reader, args=(instances, size, seconds, poll_ms, q)))
    t = time.time(); [p.start() for p in procs]
    peak_used = peak_stream = peak_stream_one = 0
    while any(p.is_alive() for p in procs):
        peak_used = max(peak_used, int(info(admin, 'memory')['used_memory']))
        usages = [u or 0 for u in admin.send([('MEMORY', 'USAGE', key(i), 'SAMPLES', 0) for i in range(instances)])]
        peak_stream = max(peak_stream, sum(usages)); peak_stream_one = max(peak_stream_one, max(usages))
        time.sleep(0.5)
    wall = time.time() - t
    c1 = info(admin, 'cpu')
    res = [q.get() for _ in procs]
    w = [x for x in res if x[0] == 'writer']; rd = [x for x in res if x[0] == 'reader']
    cpu = (float(c1['used_cpu_sys']) + float(c1['used_cpu_user']) - float(c0['used_cpu_sys']) - float(c0['used_cpu_user']))
    written = sum(x[2] for x in w)
    out = {'redis': v, 'instances': instances, 'rate_per_instance': rate, 'frame_bytes': size, 'budget_mib': budget_mib,
               'readers': readers, 'poll_ms': poll_ms, 'seconds': round(wall, 1), 'written': written,
               'written_per_s': round(written / seconds), 'redis_cpu_pct': round(100 * cpu / wall, 1),
               'xadd_batch_ms_p50': round(statistics.median(x[3] for x in w), 2),
               'xadd_batch_ms_p99': round(max(x[4] for x in w), 2),
               'stream_mib_peak_one': round(peak_stream_one / 2**20, 2), 'stream_mib_peak_all': round(peak_stream / 2**20, 2),
               'used_memory_delta_mib_peak': round((peak_used - m_base) / 2**20, 2),
               'read_per_reader': [x[1] for x in rd], 'seq_gaps': [x[2] for x in rd],
               'reader_lag_ms_p50': round(max(x[3] or 0 for x in rd)), 'reader_lag_ms_p99': round(max(x[4] or 0 for x in rd))}
    print(json.dumps(out), flush=True)

def real_keys(hexes):
    return [(f'reeve:workload:obs:{{{h}}}', f'reeve:workload:obs:{{{h}}}:ckpt') for h in hexes]

def appended_q(admin, hexes):
    replies = admin.send([('HGET', f'reeve:workload:obs:{{{h}}}:cur', 'lastQ') for h in hexes])
    return sum(int(r) for r in replies if r is not None)

def role(dotnet, name, common, extra):
    p = subprocess.Popen(['dotnet', dotnet, '--role', name] + common + extra,
                         stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
    p.drained = {'out': [], 'err': []}
    for stream, into in ((p.stdout, 'out'), (p.stderr, 'err')):
        threading.Thread(target=drain, args=(stream, p.drained[into]), daemon=True).start()
    return p

def drain(stream, into):
    for line in stream:
        into.append(line)
        if len(into) > 2 * STDERR_KEPT: del into[:len(into) - STDERR_KEPT]
    stream.close()

def kill(procs):
    for _, p in procs:
        if p.poll() is None: p.kill()
    for _, p in procs: p.wait()

def reap(p, name, timeout):
    if p.poll() is None:
        try:
            p.wait(timeout)
        except subprocess.TimeoutExpired:
            p.kill(); p.wait()
            raise RuntimeError(f'{name} had to be killed: it was still running {timeout}s past its own run')
    time.sleep(0.2)
    err = ''.join(p.drained['err']).strip()[-2000:]
    if p.returncode != 0:
        raise RuntimeError(f'{name} exited {p.returncode}: {err}')
    out = ''.join(p.drained['out']).strip()
    if not out: raise RuntimeError(f'{name} exited 0 but printed no report: {err}')
    return json.loads(out.splitlines()[-1])

def common_reader_failures(who, r, slow, instances):
    failed = []
    if r['round_failures']: failed.append(f"{who} failed {r['round_failures']} of {r['rounds']} poll rounds")
    if r['followed'] != instances: failed.append(f"{who} followed {r['followed']} of {instances} instances")
    if not r['settled'] and not slow: failed.append(f'{who} never stopped delivering')
    allowed = SLOW_GAPS if slow else COLD_START
    unexpected = {k: v for k, v in r['gaps'].items() if k not in allowed}
    if unexpected: failed.append(f'{who} reported {unexpected}')
    return failed

def slow_reader_failures(who, r, appended):
    failed = []
    if r['advances'] >= appended: failed.append(f'{who} kept up after all')
    if not r['advances']: failed.append(f'{who} was delivered nothing at all')
    if r['gaps'].keys() <= COLD_START: failed.append(f'{who} reported no loss')
    return failed

def caught_up_reader_failures(who, r, appended, attach_allowance):
    failed = []
    if r['complete'] != r['followed']: failed.append(f"{who} vouches for {r['complete']} of {r['followed']}")
    if r['highest_sum'] != appended:
        failed.append(f"{who} reached sequence {r['highest_sum']} of the {appended} appended")
    skipped = r['skipped_before_first']
    if skipped > attach_allowance:
        failed.append(f'{who} attached {skipped} entries late, past the {attach_allowance} allowed')
    if r['skipped_forward_uncovered']:
        failed.append(f"{who} was never handed {r['skipped_forward_uncovered']} of the {r['skipped_forward']} "
                      f'sequences it skipped, and no checkpoint restore carried it past them: '
                      + '; '.join(r['uncovered_samples']))
    if r['advances'] + skipped + r['skipped_forward'] != r['highest_sum']:
        failed.append(f"{who} accounts for {r['advances']} delivered, {skipped} before it attached and "
                      f"{r['skipped_forward']} skipped, of the {r['highest_sum']} it reached")
    return failed

def conditions(w, rd, instances, written, appended, attach_allowance, slowed):
    failed = []
    if w['writers_paused']: failed.append(f"{w['writers_paused']} writer(s) were paused")
    if w['writer_states'] != ['Closed']: failed.append(f"writers ended in {w['writer_states']}")
    if not w['queue_drained']: failed.append('the writer queue never drained')
    if appended != written: failed.append(f'the owner appended {appended} of the {written} it was given')
    if not w['checkpoints_accepted']: failed.append('no checkpoint was accepted')
    for n, r in enumerate(rd):
        slow = slowed and n == 0
        who = f'reader{n}' + (' (slowed)' if slow else '')
        failed += common_reader_failures(who, r, slow, instances)
        if slow:
            failed += slow_reader_failures(who, r, appended)
            continue
        failed += caught_up_reader_failures(who, r, appended, attach_allowance)
    return failed

def real_common_args(seconds, instances, rate, size, id_file, options, checkpoint_bytes, checkpoint_seconds):
    common = ['--redis', f'{HOST}:{PORT}', '--seconds', str(seconds), '--instances', str(instances),
              '--rate', str(rate), '--size', str(size), '--id-file', id_file]
    if options: common += ['--options', options]
    if checkpoint_bytes is not None: common += ['--checkpoint-bytes', str(checkpoint_bytes)]
    if checkpoint_seconds is not None: common += ['--checkpoint-seconds', str(checkpoint_seconds)]
    return common

def start_real_roles(dotnet, common, dispatch_ms, readers, poll_ms, seconds, lag_ms, consumer_delay_ms):
    procs = [('writer', role(dotnet, 'writer', common, ['--dispatch-ms', str(dispatch_ms)] if dispatch_ms else []))]
    for n in range(readers):
        extra = ['--poll-ms', str(poll_ms), '--seconds', str(seconds + 2)]
        if lag_ms and n == 0: extra += ['--lag-ms', str(lag_ms)]
        if consumer_delay_ms and n == 0: extra += ['--consumer-delay-ms', str(consumer_delay_ms)]
        procs.append((f'reader{n}', role(dotnet, 'reader', common, extra)))
    return procs

def sample_real_peaks(admin, procs, keys, t, seconds, id_file):
    peak_used = peak_stream = peak_stream_one = 0
    deadline = t + seconds + ROLE_GRACE
    while any(p.poll() is None for _, p in procs):
        if time.time() > deadline:
            kill(procs); os.unlink(id_file)
            raise RuntimeError(f'A role was still running {ROLE_GRACE}s past the row; the row was killed.')
        peak_used = max(peak_used, int(info(admin, 'memory')['used_memory']))
        usages = [u or 0 for u in admin.send([('MEMORY', 'USAGE', k, 'SAMPLES', 0) for pair in keys for k in pair])]
        per_stream = [usages[i] + usages[i + 1] for i in range(0, len(usages), 2)]
        peak_stream = max(peak_stream, sum(per_stream)); peak_stream_one = max(peak_stream_one, max(per_stream))
        time.sleep(0.5)
    return peak_used, peak_stream, peak_stream_one

def sum_gaps(rd):
    gaps = {}
    for r in rd:
        for reason, n in r['gaps'].items(): gaps[reason] = gaps.get(reason, 0) + n
    return gaps

def real_row(*, v, w, rd, instances, rate, size, budget_mib, readers, poll_ms, lag_ms, consumer_delay_ms, dispatch_ms, wall,
             seconds, written, cpu, peak_used, m_base, peak_stream, peak_stream_one, share, total, stream_ratio, total_ratio,
             bound_ok, failed, appended, gaps):
    return {'engine': 'real', 'redis': v, 'instances': instances, 'rate_per_instance': rate, 'frame_bytes': size,
               'reader_mode': rd[0]['reader_mode'],
               'budget_mib': budget_mib, 'readers': readers, 'poll_ms': poll_ms, 'lag_ms': lag_ms,
               'consumer_delay_ms': consumer_delay_ms, 'dispatch_ms': dispatch_ms, 'seconds': round(wall, 1),
               'written': written, 'written_per_s': round(written / seconds),
               'redis_cpu_pct': round(100 * cpu / wall, 1),
               'stream_mib_peak_one': round(peak_stream_one / 2**20, 2), 'stream_mib_peak_all': round(peak_stream / 2**20, 2),
               'used_memory_delta_mib_peak': round((peak_used - m_base) / 2**20, 2),
               'share_bytes': share, 'total_bytes': total, 'share_instances': w['share_instances'],
               'stream_ratio_peak': stream_ratio, 'total_ratio_peak': total_ratio,
               'bound_ok': bound_ok, 'row_ok': not failed, 'failed': failed,
               'appended': appended, 'completed': w['completed'], 'checkpoints_accepted': w['checkpoints_accepted'],
               'observed_per_reader': [r['observations'] for r in rd],
               'delivered_per_reader': [r['advances'] for r in rd],
               'attached_late_per_reader': [r['skipped_before_first'] for r in rd],
               'reached_per_reader': [r['highest_sum'] for r in rd],
               'restored_past_per_reader': [r['skipped_forward'] for r in rd],
               'restored_past_covered_per_reader': [r['skipped_forward_covered'] for r in rd],
               'restored_past_uncovered_per_reader': [r['skipped_forward_uncovered'] for r in rd],
               'uncovered_samples_per_reader': [r['uncovered_samples'] for r in rd],
               'restores_per_reader': [r['restores'] for r in rd],
               'restores_verified_per_reader': [r['restores_verified'] for r in rd],
               'restores_unverified_per_reader': [r['restores_unverified'] for r in rd],
               'rounds_per_reader': [r['rounds'] for r in rd],
               'round_failures_per_reader': [r['round_failures'] for r in rd],
               'complete_per_reader': [f"{r['complete']}/{r['followed']}" for r in rd],
               'gaps_per_reader': [r['gaps'] for r in rd], 'gaps': gaps,
               'reader_lag_ms_p50': round(max(r['reader_lag_ms_p50'] or 0 for r in rd)),
               'reader_lag_ms_p99': round(max(r['reader_lag_ms_p99'] or 0 for r in rd)),
               'host_cpu_pct': {'writer': w['host_cpu_pct'], 'readers': [r['host_cpu_pct'] for r in rd]},
               'writers_paused': w['writers_paused'], 'writer_states': w['writer_states']}

def run_real(instances, rate, size, seconds, readers, poll_ms, budget_mib, dotnet, lag_ms, consumer_delay_ms,
             dispatch_ms=0, options=None, checkpoint_bytes=None, checkpoint_seconds=None):
    if not dotnet: raise SystemExit('engine=real needs dotnet=<path to Reeve.ObservationLoad.dll>')
    admin = admin_resp(); flushall(admin)
    c0 = info(admin, 'cpu'); m_base = int(info(admin, 'memory')['used_memory']); v = info(admin, 'server')['redis_version']
    ids = [uuid.uuid4() for _ in range(instances)]
    fd, id_file = tempfile.mkstemp(prefix='obsload-ids-'); os.close(fd)
    with open(id_file, 'w') as f: f.write('\n'.join(str(u) for u in ids) + '\n')
    keys = real_keys(u.hex for u in ids)
    common = real_common_args(seconds, instances, rate, size, id_file, options, checkpoint_bytes, checkpoint_seconds)
    t = time.time()
    procs = start_real_roles(dotnet, common, dispatch_ms, readers, poll_ms, seconds, lag_ms, consumer_delay_ms)
    peak_used, peak_stream, peak_stream_one = sample_real_peaks(admin, procs, keys, t, seconds, id_file)
    wall = time.time() - t
    c1 = info(admin, 'cpu')
    reports = {name: reap(p, name, ROLE_GRACE) for name, p in procs}
    appended = appended_q(admin, [u.hex for u in ids])
    os.unlink(id_file)
    w = reports['writer']; rd = [reports[f'reader{n}'] for n in range(readers)]
    cpu = (float(c1['used_cpu_sys']) + float(c1['used_cpu_user']) - float(c0['used_cpu_sys']) - float(c0['used_cpu_user']))
    share = w['share_bytes']; total = w['total_bytes']; written = w['assigned']
    stream_ratio = round(peak_stream_one / share, 3); total_ratio = round(peak_stream / total, 3)
    gaps = sum_gaps(rd)
    bound_ok = stream_ratio <= BOUND and total_ratio <= BOUND
    attach_allowance = 2 * rate * instances
    failed = conditions(w, rd, instances, written, appended, attach_allowance, bool(lag_ms or consumer_delay_ms))
    if not bound_ok: failed.insert(0, f'the bound broke at {stream_ratio} per stream and {total_ratio} across streams')
    out = real_row(v=v, w=w, rd=rd, instances=instances, rate=rate, size=size, budget_mib=budget_mib, readers=readers,
                   poll_ms=poll_ms, lag_ms=lag_ms, consumer_delay_ms=consumer_delay_ms, dispatch_ms=dispatch_ms, wall=wall,
                   seconds=seconds, written=written, cpu=cpu, peak_used=peak_used, m_base=m_base, peak_stream=peak_stream,
                   peak_stream_one=peak_stream_one, share=share, total=total, stream_ratio=stream_ratio, total_ratio=total_ratio,
                   bound_ok=bound_ok, failed=failed, appended=appended, gaps=gaps)
    print(json.dumps(out), flush=True)

def pairs(spec):
    return [p.split('=', 1) for p in re.split(r',(?=[A-Za-z_]\w*=)', spec, flags=re.ASCII)]

def scalar(v):
    if v.isdigit(): return int(v)
    try: return float(v)
    except ValueError: return v

if __name__ == '__main__':
    for spec in sys.argv[1:]:
        run(**{k: scalar(v) for k, v in pairs(spec)})
