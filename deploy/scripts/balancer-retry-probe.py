import json
import sys
import threading
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

STUBS = ("backend", "backend2", "backend3")
REQUESTS = 6


def serve(status):
    counts = {}
    state = {"status": status}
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
            else:
                with lock:
                    counts[self.command] = counts.get(self.command, 0) + 1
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


def stub_call(name, path):
    with urllib.request.urlopen(f"http://{name}:8080{path}") as response:
        return json.load(response)


def counted(method):
    return {name: stub_call(name, "/__count").get(method, 0) for name in STUBS}


def send(method):
    data = b"{}" if method == "POST" else None
    request = urllib.request.Request("http://balancer:8080/api/probe", data=data, method=method)
    try:
        with urllib.request.urlopen(request) as response:
            return response.status
    except urllib.error.HTTPError as error:
        return error.code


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


if __name__ == "__main__":
    if sys.argv[1] == "stub":
        serve(int(sys.argv[2]))
    elif sys.argv[2] == "all-503":
        probe_all_failing()
    else:
        probe(sys.argv[2])
