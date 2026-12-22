import json
import socket
import sys
import threading
import time
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

STUBS = ("backend", "backend2", "backend3")
REACHABLE = STUBS[1:]
REQUESTS = 6
ANSWER_LIMIT_SECONDS = 5
SLOW_SECONDS = 8
LEAVING_SECONDS = 12


def serve(status):
    counts = {}
    state = {"status": status, "delay": 0}
    lock = threading.Lock()

    class Handler(BaseHTTPRequestHandler):
        def handle_any(self):
            length = int(self.headers.get("Content-Length") or 0)
            if length:
                self.rfile.read(length)
            code = 200
            if self.path == "/__count":
                body = json.dumps(counts).encode()
            elif self.path.startswith("/__status/"):
                state["status"] = int(self.path.rsplit("/", 1)[1])
                body = b"{}"
            elif self.path.startswith("/__delay/"):
                state["delay"] = int(self.path.rsplit("/", 1)[1])
                body = b"{}"
            else:
                with lock:
                    counts[self.command] = counts.get(self.command, 0) + 1
                time.sleep(state["delay"])
                body = b"{}"
                code = state["status"]
            self.send_response(code)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        do_GET = do_POST = do_PATCH = handle_any

        def log_message(self, *_):
            return None

    ThreadingHTTPServer(("0.0.0.0", 8080), Handler).serve_forever()


def refuse_to_answer_connections():
    listener = socket.create_server(("0.0.0.0", 8080), backlog=0)
    with listener, socket.create_connection(("127.0.0.1", 8080)):
        threading.Event().wait()


def stub_call(name, path):
    with urllib.request.urlopen(f"http://{name}:8080{path}") as response:
        return json.load(response)


def counted(method, names=STUBS):
    return {name: stub_call(name, "/__count").get(method, 0) for name in names}


def exchange(method):
    data = b"{}" if method == "POST" else None
    request = urllib.request.Request("http://balancer:8080/api/probe", data=data, method=method)
    try:
        with urllib.request.urlopen(request) as response:
            return response.status, response.headers["X-Reeve-Upstream"]
    except urllib.error.HTTPError as error:
        return error.code, error.headers["X-Reeve-Upstream"]


def send(method):
    return exchange(method)[0]


def run(method):
    before = counted(method)
    statuses = [send(method) for _ in range(REQUESTS)]
    after = counted(method)
    seen = {name: after[name] - before[name] for name in STUBS}
    return statuses, seen["backend"], seen["backend2"] + seen["backend3"]


def probe(method):
    statuses, failing, healthy = run(method)
    print(f"{method}: statuses={statuses} failing_upstream={failing} healthy_upstreams={healthy}")
    if failing < 1:
        sys.exit(f"{method}: no request reached the failing upstream, so nothing here proves how it is handled")
    if method == "GET":
        if statuses != [200] * REQUESTS or healthy != REQUESTS:
            sys.exit("GET: a 503 from one replica must be retried on another and answered once with 200")
    elif statuses.count(503) != failing or failing + healthy != REQUESTS:
        sys.exit("POST: a 503 must reach the client and the request must not be replayed on another replica")


def probe_all_failing():
    for name in STUBS:
        stub_call(name, "/__status/503")
    statuses, failing, healthy = run("GET")
    print(f"all replicas 503: statuses={statuses} reached_upstreams={failing + healthy}")
    if statuses != [503] * REQUESTS:
        sys.exit("a 503 from every replica must reach the client as that 503, not as the balancer's own 502")


def probe_unreachable():
    for name in REACHABLE:
        stub_call(name, "/__status/200")
    for method in ("GET", "POST"):
        before = counted(method, REACHABLE)
        answers = []
        for _ in range(REQUESTS):
            started = time.monotonic()
            status, upstreams = exchange(method)
            answers.append((status, upstreams.count(",") + 1, time.monotonic() - started))
        after = counted(method, REACHABLE)
        arrived = sum(after[name] - before[name] for name in REACHABLE)
        skipped = sum(tried > 1 and seconds > 1 for _, tried, seconds in answers)
        slowest = max(seconds for _, _, seconds in answers)
        print(
            f"{method} with an unreachable backend: statuses={[status for status, _, _ in answers]} "
            f"skipped_it={skipped} arrived={arrived} slowest={slowest:.1f}s"
        )
        if skipped < 1:
            sys.exit(f"{method}: no request waited for the unreachable backend, so nothing here proves how it is skipped")
        if any(status != 200 for status, _, _ in answers) or arrived != REQUESTS or slowest >= ANSWER_LIMIT_SECONDS:
            sys.exit(f"{method}: a backend that accepts no connection must be skipped within {ANSWER_LIMIT_SECONDS} s")


def probe_leaving():
    until = time.monotonic() + LEAVING_SECONDS
    answers = []
    while time.monotonic() < until:
        started = time.monotonic()
        status, _ = exchange("GET")
        answers.append((status, time.monotonic() - started))
    waited = sum(seconds > 1 for _, seconds in answers)
    failed = [status for status, _ in answers if status != 200]
    print(f"GET while an unreachable backend leaves the network: requests={len(answers)} waited={waited} failed={failed}")
    if waited < 1:
        sys.exit("no request waited for the leaving backend, so nothing here proves how it is skipped")
    if failed:
        sys.exit("a GET must be answered while the balancer drops a backend from its list")


def probe_slow(expected_status):
    for name in REACHABLE:
        stub_call(name, f"/__delay/{SLOW_SECONDS}")
    before = counted("GET", REACHABLE)
    status = send("GET")
    after = counted("GET", REACHABLE)
    for name in REACHABLE:
        stub_call(name, "/__delay/0")
    arrived = sum(after[name] - before[name] for name in REACHABLE)
    print(f"GET answered after {SLOW_SECONDS} s: status={status} arrived={arrived}")
    if status != expected_status or arrived != 1:
        sys.exit(f"a slow GET must reach exactly one backend and end with {expected_status}")


if __name__ == "__main__":
    if sys.argv[1] == "stub":
        serve(int(sys.argv[2]))
    elif sys.argv[1] == "unreachable":
        refuse_to_answer_connections()
    elif sys.argv[2] == "all-503":
        probe_all_failing()
    elif sys.argv[2] == "unreachable":
        probe_unreachable()
    elif sys.argv[2] == "leaving":
        probe_leaving()
    elif sys.argv[2] == "slow":
        probe_slow(200)
    elif sys.argv[2] == "read-timeout":
        probe_slow(504)
    else:
        probe(sys.argv[2])
