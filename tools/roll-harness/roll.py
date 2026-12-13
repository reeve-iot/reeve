#!/usr/bin/env python3
"""Host roll harness driver: rolls the three-replica stack one replica at a time and runs seven checks on every step.

Exit 0 all checks held, 1 a check failed, 2 an
infrastructure fault or an incomplete step x check matrix. Python standard library only; docker, psql and
redis-cli run through `docker compose exec`. See docs/development/e2e-testing.md, "Host roll harness".

    roll.py --project P --pair-file FILE [--out DIR]
    roll.py --self-test
"""

from __future__ import annotations

import argparse
import hashlib
import http.cookiejar
import io
import json
import os
import re
import secrets
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.error
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
WASM = os.path.join(REPO, "backend", "tests", "Fixtures", "wasm")
SWITCH_KEY = "switch.channels[1].isOn"
SWITCH_PLUGIN = "roll.switch-endpoint"
SWITCH_SOURCE = "endpoint-switch-1"
PEER_REPOSITORIES = ("roll/p1", "roll/p2", "roll/p3")
PEER_SERVICE_WASM = "peer-service.wasm"
NATIVE_TEMPLATE = "native.json"
NATIVE_REPOSITORY = "roll/native"
NATIVE_PLUGIN = "hello-world"
NATIVE_FIXTURE = os.path.join(REPO, "backend", "tests", "Fixtures", "HelloWorldPlugin")
NATIVE_DLL = "HelloWorldPlugin.dll"
POOL_SERVICE = "plugin-pool"
POOL_TOKEN_FILE = "plugin-pool-token"
POOL_ID = "main"
POOL_GATEWAY_URL = "http://balancer:8080"
WORKLOAD_TEMPLATE = "workload.json"
DEVICES_PATH = "/api/devices"
UNUSED_WORKDIR = "/nonexistent"
COMPOSE_FILES = ["deploy/docker-compose.yml", "deploy/docker-compose.multi.yml", "deploy/docker-compose.plugin-pool.yml",
                 "deploy/docker-compose.roll.yml"]
REPLICAS = ["backend", "backend2", "backend3"]
REPLICA_IDS = ["reeve-backend", "reeve-backend-2", "reeve-backend-3"]
TRIGGER_ARM_SECONDS = 35
LAST_RELEASE_WITHOUT_ASK_KEY = (1, 0, 1)
SETTLE_SECONDS = 15
REMOVED_UNIT_KINDS = {"system-plugin-bootstrap"}
CHECKS = {1: "sign-in and config write", 2: "event fires once", 3: "one owner per unit kind",
          4: "plugin update refused, then accepted", 5: "parameter encryption", 6: "outsider refused with reason",
          7: "native type runs in the default pool"}


def accepts_unauthenticated_asks(old_version: str) -> bool:
    """An old side that predates the Ask key neither signs nor verifies, so the candidate takes its unsigned Asks."""
    core = old_version.split("+", 1)[0].split("-", 1)[0]
    return tuple(int(part) for part in core.split(".")) <= LAST_RELEASE_WITHOUT_ASK_KEY


class Fault(Exception):
    """An infrastructure problem: the run proves nothing."""


def log(message: str) -> None:
    print(f"[roll] {message}", flush=True)


def sh(args: list[str], check: bool = True, input_text: str | None = None, timeout: int = 900, env: dict | None = None) -> subprocess.CompletedProcess:
    result = subprocess.run(args, capture_output=True, text=True, input=input_text, timeout=timeout, env=env)
    if check and result.returncode != 0:
        raise Fault(f"{' '.join(args[:6])} failed ({result.returncode}): {result.stderr.strip()[-600:]}")
    return result


REDIS_CLI_SCRIPT = 'REDISCLI_AUTH="$(cat /run/secrets/redis_password)" exec redis-cli -e "$@"'


def old_image_reference(base: str, pair: dict[str, str]) -> str:
    return f"{base}:{pair['old_version']}"


def check_redis_script_runs(script: str, failures: list[str]) -> None:
    sentinel = "sentinel-redis-password"
    caller = ["--pattern", "k:*", "it's \"quoted\" and spaced", "0"]
    work = tempfile.mkdtemp()
    try:
        record = os.path.join(work, "record")
        stubs = {
            "cat": f"#!/bin/sh\nprintf '%s' '{sentinel}'\n",
            "redis-cli": f"#!/bin/sh\n{{ printf '%s\\n' \"$REDISCLI_AUTH\"; for a in \"$@\"; do printf '%s\\n' \"$a\"; done; }} > '{record}'\n",
        }
        for name, body in stubs.items():
            path = os.path.join(work, name)
            with open(path, "w") as handle:
                handle.write(body)
            os.chmod(path, 0o700)
        result = subprocess.run(["sh", "-c", script, "redis-cli", *caller], capture_output=True, text=True,
                                env={"PATH": f"{work}:/usr/bin:/bin"})
        if result.returncode != 0 or not os.path.exists(record):
            failures.append(f"the Redis script did not run its redis-cli: {result.returncode} {result.stderr.strip()}")
            return
        with open(record) as handle:
            seen = handle.read().split("\n")[:-1]
        auth, arguments = seen[0], seen[1:]
        if arguments != ["-e", *caller]:
            failures.append(f"redis-cli saw {arguments!r}, wanted -e first and the caller's arguments intact")
        if auth != sentinel:
            failures.append("redis-cli did not get the password in REDISCLI_AUTH")
        if any(sentinel in argument for argument in arguments):
            failures.append("the Redis password reached redis-cli's arguments")
    finally:
        shutil.rmtree(work, ignore_errors=True)


def until(what: str, predicate, timeout: float, interval: float = 2.0):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        try:
            last = predicate()
            if last:
                return last
        except Fault:
            raise
        except Exception as exc:
            last = exc
        time.sleep(interval)
    raise Fault(f"timed out after {timeout:.0f}s waiting for {what} (last: {last!r})")


class Stack:
    def __init__(self, project: str, workdir: str, images: dict[str, str]):
        self.project, self.workdir, self.images = project, workdir, images
        self.env_file = os.path.join(workdir, "roll.env")
        self.secret_env: dict[str, str] = {}
        self.admin_initial = "Roll" + secrets.token_urlsafe(12).replace("-", "x").replace("_", "y") + "!1"
        self.admin = self.admin_initial + "Z"
        self.jars: dict[str, http.cookiejar.CookieJar] = {}
        self.db = "reeve"
        self.pool_image = next(iter(images.values()), "")
        self.pool_stamp = ""
        self.pool_token_file = os.path.join(workdir, POOL_TOKEN_FILE)

    def compose(self, *args: str, check: bool = True, input_text: str | None = None, extra_env: dict | None = None, timeout: int = 900):
        base = ["docker", "compose", "-p", self.project, "--env-file", self.env_file]
        for name in COMPOSE_FILES:
            base += ["-f", os.path.join(REPO, name)]
        env = dict(os.environ, **self.secret_env, **{f"ROLL_IMAGE_{i + 1}": self.images[REPLICAS[i]] for i in range(3)},
                   ROLL_POOL_IMAGE=self.pool_image, ROLL_POOL_TOKEN_FILE=self.pool_token_file,
                   REEVE_POOL_GATEWAY_URL=POOL_GATEWAY_URL, REEVE_POOL_ID=POOL_ID)
        env.update(extra_env or {})
        return sh(base + list(args), check=check, input_text=input_text, env=env, timeout=timeout)

    def prepare(self, accept_unauthenticated_asks: bool) -> None:
        self.secret_env = {"ROLL_SECRET_POSTGRES_PASSWORD": secrets.token_hex(16), "ROLL_SECRET_JWT_SIGNING_KEY": secrets.token_hex(48),
                           "ROLL_SECRET_BOOTSTRAP_ADMIN_PASSWORD": self.admin_initial,
                           "ROLL_SECRET_OIDC_STATE_SIGNING_KEY": secrets.token_hex(48),
                           "ROLL_SECRET_REDIS_PASSWORD": secrets.token_hex(32),
                           "ROLL_SECRET_CLUSTER_ASK_KEY": secrets.token_hex(32)}
        with open(self.pool_token_file, "w") as handle:
            handle.write(f"rpt_{secrets.token_urlsafe(32)}\n")
        os.chmod(self.pool_token_file, 0o644)
        with open(self.env_file, "w") as handle:
            handle.write(f"POSTGRES_DB={self.db}\nPOSTGRES_USER=reeve\nPOSTGRES_PORT=\nREDIS_PORT=\n"
                         f"CLUSTER_ACCEPT_UNAUTHENTICATED_ASKS={str(accept_unauthenticated_asks).lower()}\n")

    def create_pool(self) -> None:
        status, body = self.call("backend", "POST", "/api/plugins/pools", {"id": POOL_ID, "name": "Roll pool"})
        if status != 201:
            raise Fault(f"creating the pool {POOL_ID}: {status} {body}")
        with open(self.pool_token_file, "r+") as handle:
            handle.seek(0)
            handle.write(f"{body['token']}\n")
            handle.truncate()
        self.compose("up", "-d", "--no-deps", POOL_SERVICE)
        status, body = self.call("backend", "POST", f"/api/plugins/pools/{POOL_ID}/default")
        if status != 204:
            raise Fault(f"making the pool {POOL_ID} the default: {status} {body}")

    def psql(self, sql: str) -> str:
        return self.compose("exec", "-T", "timescaledb", "psql", "-At", "-U", "reeve", "-d", self.db, "-c", sql).stdout.strip()

    def redis(self, *args: str) -> str:
        return self.compose("exec", "-T", "redis", "sh", "-c", REDIS_CLI_SCRIPT, "redis-cli", *args).stdout.strip()

    def report_switch(self, payload: str) -> None:
        status, body = self.call("backend", "POST", f"/api/plugins/{SWITCH_PLUGIN}/switch", payload)
        if status != 204:
            raise Fault(f"switch report {payload}: {status} {body}")

    def call(self, replica: str, method: str, path: str, body=None, cookie: str | None = None, timeout: int = 60):
        jar = self.jars.setdefault(replica, http.cookiejar.CookieJar())
        opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(jar))
        if isinstance(body, str):
            data, content_type = body.encode(), "text/plain"
        else:
            data, content_type = (json.dumps(body).encode() if body is not None else None), "application/json"
        request = urllib.request.Request(f"http://{replica}:8080{path}", data=data, method=method,
                                         headers={"Content-Type": content_type})
        if cookie:
            request.add_header("Cookie", cookie)
        try:
            with opener.open(request, timeout=timeout) as response:
                raw = response.read()
                text = raw.decode(errors="replace")
                is_json = "json" in response.headers.get("Content-Type", "")
                return response.status, (json.loads(raw) if raw and is_json else text or None)
        except urllib.error.HTTPError as exc:
            raw = exc.read()
            try:
                return exc.code, json.loads(raw)
            except ValueError:
                return exc.code, {"raw": raw.decode(errors="replace")[:300]}

    def call_ok(self, replica: str, method: str, path: str, body=None, timeout: int = 60):
        status, answer = self.call(replica, method, path, body, timeout=timeout)
        if not 200 <= status < 300:
            raise Fault(f"{method} {path} on {replica}: {status} {str(answer)[:600]}")
        return answer

    def cookie_of(self, replica: str) -> str:
        return "; ".join(f"{c.name}={c.value}" for c in self.jars[replica])

    def login(self, replica: str) -> None:
        for password in (self.admin_initial, self.admin):
            status, body = self.call(replica, "POST", "/api/auth/login", {"userName": "admin", "password": password})
            if status == 200 and (body or {}).get("requiresPasswordChange"):
                self.call(replica, "POST", "/api/auth/change-bootstrap-password", {"currentPassword": password, "newPassword": self.admin})
            if self.call(replica, "GET", "/api/auth/me")[0] == 200:
                return
        raise Fault(f"could not sign in on {replica}")

    def ready(self, replica: str) -> bool:
        status, body = self.call(replica, "GET", "/health/ready", timeout=5)
        if status != 200:
            raise RuntimeError(f"/health/ready answered {status}: {str(body)[:300]}")
        return True

    def members(self) -> dict[str, tuple[str, str]]:
        rows = self.psql("SELECT replica_id, state, version FROM reeve_cluster.member WHERE lease_expires_at > clock_timestamp()")
        found = {}
        for row in filter(None, rows.splitlines()):
            replica_id, state, version = row.split("|")
            found[replica_id] = (state, version)
        return found

    def replace(self, replica: str, image: str, expected_version: str) -> None:
        self.images[replica] = image
        log(f"replacing {replica} with {image}")
        self.compose("up", "-d", "--no-deps", "--force-recreate", replica)
        index = REPLICAS.index(replica)
        until(f"{replica} ready", lambda: self.ready(replica), 420)
        until(f"{replica} active as {expected_version}",
              lambda: self.members().get(REPLICA_IDS[index], ("", ""))[0] == "active"
              and self.members()[REPLICA_IDS[index]][1].split("+")[0] == expected_version.split("+")[0], 180)
        self.login(replica)


    def replace_pool(self, image: str, stamp: str) -> None:
        self.pool_image, self.pool_stamp = image, stamp
        log(f"replacing {POOL_SERVICE} with {image}")
        self.compose("up", "-d", "--no-deps", "--force-recreate", POOL_SERVICE)


def tar_layer(name: str, data: bytes) -> bytes:
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w") as archive:
        info = tarfile.TarInfo(name)
        info.size = len(data)
        archive.addfile(info, io.BytesIO(data))
    return buffer.getvalue()


def push_plugin(workdir: str, repo: str, version: str, template: str, module: str, fields: dict[str, str]) -> None:
    with open(os.path.join(WASM, module), "rb") as handle:
        wasm = handle.read()
    manifest = open(os.path.join(HERE, "plugins", template)).read()
    values = dict(fields, __VERSION__=version, __SHA256__=hashlib.sha256(wasm).hexdigest())
    for key, value in values.items():
        manifest = manifest.replace(key, value)
    json.loads(manifest)
    folder = os.path.join(workdir, f"oci-{repo.replace('/', '_')}-{version}")
    os.makedirs(folder, exist_ok=True)
    with open(os.path.join(folder, "layer.tar"), "wb") as handle:
        handle.write(tar_layer(module, wasm))
    with open(os.path.join(folder, "reeve-plugin.json"), "w") as handle:
        handle.write(manifest)
    subprocess.run(["oras", "push", "--plain-http", f"registry:5000/{repo}:{version}",
                    "--config", "reeve-plugin.json:application/vnd.reeve.plugin.config.v1+json",
                    "layer.tar:application/vnd.reeve.plugin.layer.v1.tar"], cwd=folder, check=True, capture_output=True, timeout=120)


def build_is(build: str, stamp: str) -> bool:
    if "+roll." in build and "+roll." not in stamp:
        return False
    return build == stamp or build.startswith(stamp + ".") or build.startswith(stamp + "+")


def sdk_version() -> str:
    with open(os.path.join(REPO, "Directory.Packages.props")) as handle:
        found = re.search(r"<ReeveSdkVersion>(.*?)</ReeveSdkVersion>", handle.read())
    if found is None:
        raise Fault("ReeveSdkVersion is not set in Directory.Packages.props")
    return found.group(1)


def push_native_plugin(workdir: str, repo: str, version: str) -> None:
    build = os.path.join(workdir, "native-build")
    sh(["dotnet", "publish", os.path.join(NATIVE_FIXTURE, "HelloWorldPlugin.csproj"), "-c", "Release", "-o", build, "-m:1"], timeout=900)
    with open(os.path.join(build, NATIVE_DLL), "rb") as handle:
        dll = handle.read()
    sdk = sdk_version()
    manifest = open(os.path.join(HERE, "plugins", NATIVE_TEMPLATE)).read()
    for key, value in {"__VERSION__": version, "__SDK_VERSION__": sdk, "__SHA256__": hashlib.sha256(dll).hexdigest()}.items():
        manifest = manifest.replace(key, value)
    folder = os.path.join(workdir, f"oci-{repo.replace('/', '_')}-{version}")
    os.makedirs(folder, exist_ok=True)
    with open(os.path.join(folder, NATIVE_DLL), "wb") as handle:
        handle.write(dll)
    with open(os.path.join(folder, "layer.tar"), "wb") as handle:
        handle.write(tar_layer(NATIVE_DLL, dll))
    with open(os.path.join(folder, "reeve-plugin.json"), "w") as handle:
        handle.write(manifest)
    tool = os.path.join(workdir, "plugindev")
    if not os.path.isdir(tool):
        sh(["dotnet", "tool", "install", "Reeve.PluginDev", "--version", sdk, "--tool-path", tool,
            "--add-source", "https://api.nuget.org/v3/index.json"], timeout=300)
    sh([os.path.join(tool, "reeve-plugindev"), "declare", "--manifest", os.path.join(folder, "reeve-plugin.json")], timeout=300)
    subprocess.run(["oras", "push", "--plain-http", f"registry:5000/{repo}:{version}",
                    "--config", "reeve-plugin.json:application/vnd.reeve.plugin.config.v1+json",
                    "layer.tar:application/vnd.reeve.plugin.layer.v1.tar"], cwd=folder, check=True, capture_output=True, timeout=120)


class Run:
    def __init__(self, stack: Stack, pair: dict[str, str], workdir: str):
        self.stack, self.pair, self.workdir = stack, pair, workdir
        self.results: dict[str, dict[int, tuple[str, str]]] = {}
        self.repo_ids: dict[str, str] = {}
        self.plugin_ids: dict[str, str] = {}
        self.instance_ids: dict[str, str] = {}
        self.workflow_id = ""
        self.automation_id = ""
        self.device_id = ""
        self.owned_baseline: set[str] = set()
        self.old_caps: set[str] = set()
        self.uniform_updates: set[str] = set()
        self.sentinel = 0
        self.out = "roll-out"

    def install(self, replica: str, repo: str, version: str, name: str, config: dict | None = None, deploy: bool = False):
        body = {"version": version, "displayName": name, "isEnabled": True, "acknowledgedAnomalies": ["unsigned_install"],
                "workloadConsentAcknowledged": True}
        if repo in self.instance_ids:
            body["instanceId"] = self.instance_ids[repo]
        if config:
            body["config"] = config
        if deploy:
            body["deploymentParameters"] = {"apiKey": "baseline"}
        for _ in range(2):
            status, answer = self.stack.call(replica, "POST", f"/api/plugins/repositories/{self.repo_ids[repo]}/install", body, timeout=240)
            if status == 409 and (answer or {}).get("reason") == "requires_confirmation":
                body["acknowledgedAnomalies"] = sorted({a["code"] for a in answer.get("anomalies", [])} | {"unsigned_install"})
                continue
            return status, answer
        return status, answer

    def add_repository(self, replica: str, repo: str) -> None:
        status, body = self.stack.call(replica, "POST", "/api/plugins/repositories",
                                       {"slug": f"registry:5000/{repo}", "displayName": repo, "provider": "Oci"})
        if status not in (200, 201):
            raise Fault(f"adding repository {repo}: {status} {body}")
        self.repo_ids[repo] = body["id"]
        status, body = self.stack.call(replica, "POST", f"/api/plugins/repositories/{body['id']}/sync", timeout=240)
        if status != 204:
            raise Fault(f"syncing repository {repo}: {status} {body}")

    def baseline(self) -> None:
        s = self.stack
        r = "backend"
        orchestrator = "/api/integrations/workload-orchestrator"
        s.call_ok(r, "PUT", f"{orchestrator}/providers/manual", {})
        s.call_ok(r, "PUT", f"{orchestrator}/selection", {"provider": "manual", "mirrors": []})
        s.call_ok(r, "PUT", f"{orchestrator}/reconciliation-paused", {"paused": False})
        types = {"roll/switch": ("switch.json", "switch-endpoint.wasm", {}, ["1.0.0"]),
                 PEER_REPOSITORIES[0]: (WORKLOAD_TEMPLATE, PEER_SERVICE_WASM, {"__PLUGIN_TYPE_ID__": "roll.echo-1"}, ["1.0.0", "2.0.0"]),
                 PEER_REPOSITORIES[1]: (WORKLOAD_TEMPLATE, PEER_SERVICE_WASM, {"__PLUGIN_TYPE_ID__": "roll.echo-2"}, ["1.0.0", "2.0.0"]),
                 PEER_REPOSITORIES[2]: (WORKLOAD_TEMPLATE, PEER_SERVICE_WASM, {"__PLUGIN_TYPE_ID__": "roll.echo-3"}, ["1.0.0"])}
        for repo, (template, module, fields, versions) in types.items():
            for version in versions:
                push_plugin(self.workdir, repo, version, template, module, fields)
            self.add_repository(r, repo)
        self.plugin_ids = dict(zip(PEER_REPOSITORIES, ("roll.echo-1", "roll.echo-2", "roll.echo-3")))
        status, body = self.install(r, "roll/switch", "1.0.0", "Roll switch")
        if status not in (200, 201):
            raise Fault(f"switch install: {status} {body}")
        for repo in PEER_REPOSITORIES:
            status, body = self.install(r, repo, "1.0.0", repo, deploy=True)
            if status not in (200, 201):
                raise Fault(f"{repo} 1.0.0 install: {status} {body}")
            status, body = s.call(r, "POST", "/api/plugins/instances", {
                "pluginTypeId": self.plugin_ids[repo], "displayName": repo, "isEnabled": True, "config": {},
                "deploymentParameters": {"apiKey": "baseline"}})
            if status not in (200, 201):
                raise Fault(f"{repo} instance: {status} {body}")
            self.instance_ids[repo] = body["id"]
        push_native_plugin(self.workdir, NATIVE_REPOSITORY, "1.0.0")
        self.add_repository(r, NATIVE_REPOSITORY)
        status, body = self.install(r, NATIVE_REPOSITORY, "1.0.0", "Roll native type")
        if status not in (200, 201):
            raise Fault(f"native type install: {status} {body}")
        status, body = s.call(r, "POST", "/api/plugins/instances", {
            "pluginTypeId": NATIVE_PLUGIN, "displayName": "Roll native type", "isEnabled": True, "config": {}})
        if status not in (200, 201):
            raise Fault(f"native type instance: {status} {body}")
        status, body = s.call(r, "POST", "/api/plugins/instances", {
            "pluginTypeId": SWITCH_PLUGIN, "displayName": "Roll switch", "isEnabled": True, "config": {}})
        if status not in (200, 201, 409):
            raise Fault(f"switch instance: {status} {body}")
        until("the switch endpoint", lambda: s.call(r, "POST", f"/api/plugins/{SWITCH_PLUGIN}/switch", "OFF")[0] == 204, 180)
        self.device_id = until("the switch device", lambda: next(
            (d["id"] for d in s.call(r, "GET", DEVICES_PATH)[1] or [] if d.get("sourceId") == SWITCH_SOURCE), None), 180)
        status, body = s.call(r, "POST", "/api/workflows", {
            "Name": "roll-count", "DefinitionJson": json.dumps({"nodes": [{"id": "__workflow_input__", "blockTypeId": "WorkflowInput",
                                                                         "position": {"x": 0, "y": 0}, "configuration": {}}], "edges": []})})
        if status not in (200, 201):
            raise Fault(f"workflow: {status} {body}")
        self.workflow_id = (body.get("workflow") or body)["id"]
        self.automation_id = self.make_automation(r, "roll-trigger")
        log("baseline fixtures in place; the trigger arms on the next 30s sync")

    def make_automation(self, replica: str, name: str) -> str:
        config = {"deviceId": self.device_id, "canonicalCapabilityKey": SWITCH_KEY, "toValue": "true"}
        status, body = self.stack.call(replica, "POST", "/api/automations", {
            "Name": name, "WorkflowId": self.workflow_id,
            "Triggers": [{"TriggerTypeId": "StateChange", "ConfigurationJson": json.dumps(config)}]})
        if status not in (200, 201):
            raise Fault(f"automation {name}: {status} {body}")
        return body["id"]

    def live_replicas(self) -> list[str]:
        return [REPLICAS[i] for i in range(3) if REPLICA_IDS[i] in self.stack.members()]

    def builds(self) -> dict[str, str]:
        members = self.stack.members()
        return {REPLICAS[i]: members[REPLICA_IDS[i]][1] for i in range(3)}

    def session_refusal(self, a: str) -> str | None:
        s = self.stack
        s.login(a)
        cookie = s.cookie_of(a)
        for replica in REPLICAS:
            if s.call(replica, "GET", "/api/auth/me", cookie=cookie)[0] != 200:
                return f"a session from {a} is refused by {replica}"
        return None

    def write_failure(self, writer: str, tag: str) -> str | None:
        s = self.stack
        status, body = s.call(writer, "POST", "/api/rooms", {"name": f"roll-room-{writer}-{tag}", "sortOrder": 0, "icon": None})
        if status != 201:
            return f"room write via {writer}: {status} {str(body)[:120]}"
        status, helper = s.call(writer, "POST", "/api/helpers", {
            "Type": "ExpressionDerived", "Name": f"roll_{writer}_{tag}", "DisplayName": f"roll {writer}", "ValueJson": "0",
            "ConfigJson": "{}", "ExpressionBody": "1 + 1", "ResultType": "Int"})
        if status != 201:
            return f"helper write via {writer}: {status} {str(helper)[:120]}"
        status, auto = s.call(writer, "POST", "/api/automations", {"Name": f"roll-auto-{writer}-{tag}", "WorkflowId": self.workflow_id, "Triggers": []})
        if status != 201:
            return f"automation write via {writer}: {status} {str(auto)[:120]}"
        for reader in REPLICAS:
            if reader == writer:
                continue
            for path in (f"/api/automations/{auto['id']}",):
                if s.call(reader, "GET", path)[0] != 200:
                    return f"{reader} has not applied the automation written via {writer}"
        return None

    def check1(self, mixed_pair: tuple[str, str]) -> tuple[bool, str]:
        refusal = self.session_refusal(mixed_pair[0])
        if refusal is not None:
            return False, refusal
        tag = f"{int(time.time())}"
        for writer in REPLICAS:
            failure = self.write_failure(writer, tag)
            if failure is not None:
                return False, failure
        return True, "sessions and three kinds of write cross builds"

    def executions(self) -> int:
        _, body = self.stack.call("backend", "GET", f"/api/automations/{self.automation_id}/executions?take=1")
        return int((body or {}).get("totalCount", (body or {}).get("total", 0)))

    def switch_state(self, replica: str) -> bool | None:
        devices = self.stack.call(replica, "GET", DEVICES_PATH)[1] or []
        for device in devices:
            if device.get("sourceId") == SWITCH_SOURCE:
                value = (device.get("canonicalState") or {}).get(SWITCH_KEY) or {}
                return value.get("toggle")
        return None

    def switch_seen(self, wanted: bool) -> str | None:
        """None when every replica shows the switch as wanted, else what each one shows (and the raw entry once)."""
        states = {r: self.switch_state(r) for r in REPLICAS}
        if all(state is wanted for state in states.values()):
            return None
        raw = next((d for d in self.stack.call("backend", "GET", DEVICES_PATH)[1] or [] if d.get("sourceId") == SWITCH_SOURCE), None)
        return f"{states}; backend's entry: {json.dumps({k: (raw or {}).get(k) for k in ('deviceType', 'availability', 'capturedAtUtc', 'lastSeenAtUtc', 'canonicalState', 'unmappedProperties', 'availabilityDescriptor')})[:700]}"

    def check2(self) -> tuple[bool, str]:
        s = self.stack
        s.redis("EVAL", "for _,k in ipairs(redis.call('KEYS','holder-claim:fire:*')) do redis.call('DEL',k) end return 1", "0")
        for wanted, payload in ((False, "OFF"), (True, "ON")):
            if wanted:
                time.sleep(TRIGGER_ARM_SECONDS)
                before = self.executions()
            s.report_switch(payload)
            try:
                until(f"every replica to show the switch {payload}", lambda w=wanted: self.switch_seen(w) is None, 60, 1)
            except Fault:
                return False, f"after {payload} the replicas show {self.switch_seen(wanted)}"
        until("an execution", lambda: self.executions() > before, 90, 2)
        time.sleep(SETTLE_SECONDS)
        runs = self.executions() - before
        keys = [k for k in s.redis("--scan", "--pattern", "holder-claim:fire:*").splitlines() if k]
        if runs != 1 or len(keys) != 1:
            return False, f"{runs} run(s) and {len(keys)} fire key(s) for one event"
        return True, "one run, one fire key"

    def capabilities(self) -> dict[str, set[str]]:
        out = {}
        for row in filter(None, self.stack.psql("SELECT replica_id, array_to_string(capabilities, ',') FROM reeve_cluster.member WHERE lease_expires_at > clock_timestamp()").splitlines()):
            replica_id, caps = row.split("|", 1)
            out[replica_id] = {c for c in caps.split(",") if c.startswith("unit:")}
        return out

    def check3(self, new_stamp: str) -> tuple[bool, str]:
        members = self.stack.members()
        caps = self.capabilities()
        if not self.old_caps:
            self.old_caps = set().union(*caps.values())
            rows = self.stack.psql("SELECT DISTINCT kind FROM reeve_cluster.owned")
            self.owned_baseline = {r for r in rows.splitlines() if r}
            return True, f"baseline: {len(self.old_caps)} unit capabilities, {len(self.owned_baseline)} owned kinds"
        removed = {f"unit:{kind}" for kind in REMOVED_UNIT_KINDS}
        expected = self.old_caps - removed
        for rid, c in caps.items():
            if members[rid][1] == new_stamp and not expected <= c:
                return False, f"{rid} lacks {sorted(expected - c)}"
        rows = self.stack.psql("SELECT kind, key, owner_replica FROM reeve_cluster.owned")
        seen = set()
        for row in filter(None, rows.splitlines()):
            kind, key, owner = row.split("|")
            if (kind, key) in seen:
                return False, f"two rows for {kind}/{key}"
            seen.add((kind, key))
            if kind in REMOVED_UNIT_KINDS:
                continue
            if kind in self.owned_baseline and owner and (owner not in caps or f"unit:{kind}" not in caps[owner]):
                return False, f"{kind}/{key} is owned by {owner}, a member without that capability"
        held = sorted(REMOVED_UNIT_KINDS & {c.removeprefix("unit:") for c in self.old_caps} | REMOVED_UNIT_KINDS & self.owned_baseline)
        suffix = f"; removed kinds the baseline held: {', '.join(held)}" if held else ""
        return True, "capabilities additive; every owned kind has an owner holding its capability" + suffix

    def check4(self, mixed: bool, leg: str, replica_pair: tuple[str, str]) -> tuple[bool, str]:
        repo = PEER_REPOSITORIES[0] if leg == "forward" else PEER_REPOSITORIES[1]
        if mixed:
            for replica in replica_pair:
                status, body = self.install(replica, repo, "2.0.0", repo, deploy=True)
                if status != 409 or (body or {}).get("errorCode") != "host_builds_mixed" or (body or {}).get("reason") != "host_builds_mixed":
                    return False, f"update via {replica} answered {status} {str(body)[:140]}"
            return True, "409 host_builds_mixed from both builds"
        status, body = self.install(replica_pair[0], repo, "2.0.0", repo, deploy=True)
        if status not in (200, 201):
            return False, f"uniform update answered {status} {str(body)[:140]}"
        intent = (body or {}).get("workloadUpdateIntentId")
        installed = lambda: self.stack.psql(f"SELECT \"InstalledVersion\" FROM integration.plugin_installations WHERE \"PluginTypeId\"='{self.plugin_ids[repo]}'") == "2.0.0"
        try:
            until("the update to land", installed, 180, 5)
            return True, "update accepted and installed"
        except Fault:
            return (True, f"update accepted (intent {intent}); the walk did not finish in 180 s") if intent else (False, "accepted, never installed")

    def check5(self) -> tuple[bool, str]:
        repo = PEER_REPOSITORIES[2]
        self.sentinel += 1
        value = f"roll-sentinel-{self.sentinel}-{secrets.token_hex(6)}"
        status, workloads = self.stack.call("backend", "GET", "/api/workloads")
        rows = [w for w in (workloads or {}).get("instances", []) if w.get("pluginTypeId") == self.plugin_ids[repo]]
        if not rows:
            return False, "no workload instance for the fixture"
        status, body = self.stack.call("backend", "PUT", f"/api/workloads/{rows[0]['id']}/parameters", {"parameters": {"apiKey": value}})
        if status != 200:
            return False, f"parameter write answered {status} {str(body)[:120]}"
        stored = self.stack.psql("SELECT row_to_json(w) FROM workloads.workload_instances w")
        if value in stored:
            return False, "the sentinel is stored in plaintext"
        if "enc:v1:" not in stored:
            return False, "no enc:v1: value in the stored row"
        return True, "stored encrypted (direct read of the row)"

    def check6(self, candidate_image: str) -> tuple[bool, str]:
        s = self.stack
        outsider = "reeve-roll-outsider"
        started = time.monotonic()
        result = s.compose("run", "--no-deps", "--rm", "-T", "-e", f"REPLICA_ID={outsider}", "backend3", "--roll-from-for-testing", "99.0.0",
                           extra_env={"ROLL_IMAGE_3": candidate_image}, check=False, timeout=240)
        if result.returncode != 76:
            return False, f"outsider exited {result.returncode} after {time.monotonic() - started:.0f}s: {(result.stderr or result.stdout)[-200:]}"
        reason = s.psql(f"SELECT \"LastFailureReason\" FROM bootstrap.replica_boot_state WHERE \"ReplicaId\"='{outsider}'")
        failures = s.psql(f"SELECT \"ConsecutiveFailures\" FROM bootstrap.replica_boot_state WHERE \"ReplicaId\"='{outsider}'")
        joined = s.psql(f"SELECT count(*) FROM reeve_cluster.member WHERE replica_id='{outsider}'")
        if not reason.startswith("[window] "):
            return False, f"recorded reason '{reason[:80]}' does not start with [window]"
        if failures != "0" or joined != "0":
            return False, f"consecutive failures {failures}, member rows {joined}"
        _, body = s.call("backend", "GET", "/api/system/status")
        replicas = [r for box in (body or {}).get("boxes", []) if box.get("id") == "cluster"
                    for r in (box.get("detail") or {}).get("replicas", [])]
        if not any(r.get("bootState") == "Refused" and r.get("refusalReason") for r in replicas if r.get("replicaId") == outsider):
            return False, "the status page does not carry the refusal reason"
        return True, "exit 76, [window] reason recorded, no consecutive failure, no member row"

    def native_in_default_pool(self, replica: str, stamp: str) -> bool:
        status, pools = self.stack.call(replica, "GET", "/api/plugins/pools")
        if status != 200:
            raise RuntimeError(f"/api/plugins/pools answered {status} on {replica}")
        pool = next((p for p in pools if p.get("isDefault")), None)
        if pool is None or not pool.get("connected") or not build_is(str(pool.get("build") or ""), stamp):
            raise RuntimeError(f"the default pool is {pool and {k: pool.get(k) for k in ('connected', 'build')}} on {replica}, not connected as {stamp}")
        running = [i for t in pool.get("types") or [] if t.get("pluginTypeId") == NATIVE_PLUGIN
                   for i in t.get("instances") or [] if i.get("runningPoolId") == pool.get("id")]
        if not running:
            raise RuntimeError(f"no instance of {NATIVE_PLUGIN} runs in the default pool, seen from {replica}")
        return True

    def check7(self) -> tuple[bool, str]:
        stamp = self.stack.pool_stamp
        serving = [replica for replica, build in self.builds().items() if build_is(build, stamp)]
        if not serving:
            return False, f"no replica runs the build {stamp} of the default pool"
        for replica in serving:
            until(f"{NATIVE_PLUGIN} running in the default pool of build {stamp}, seen from {replica}",
                  lambda r=replica: self.native_in_default_pool(r, stamp), 180, 5)
        return True, f"the default pool of build {stamp} runs the native instance, seen from {', '.join(serving)}"

    def record(self, step: str, number: int, outcome: tuple[bool, str] | tuple[str, str]) -> None:
        verdict = outcome[0] if isinstance(outcome[0], str) else ("pass" if outcome[0] else "fail")
        self.results.setdefault(step, {})[number] = (verdict, outcome[1])
        log(f"{step} check {number} ({CHECKS[number]}): {verdict}: {outcome[1]}")

    def guarded(self, step: str, number: int, fn) -> None:
        try:
            self.record(step, number, fn())
        except Fault as exc:
            self.record(step, number, (False, f"fault: {exc}"))

    def run_checks(self, step: str, new_stamp: str, mixed: bool, leg: str, leg_end: bool, candidate_image: str, baseline: bool = False) -> None:
        builds = self.builds()
        ordered = sorted(REPLICAS, key=lambda r: builds.get(r, ""))
        pair = (ordered[0], ordered[-1])
        self.guarded(step, 1, lambda: self.check1(pair))
        self.guarded(step, 2, self.check2)
        self.guarded(step, 3, lambda: self.check3(new_stamp))
        if baseline:
            self.record(step, 4, ("na", "the baseline installs are the fixture"))
        else:
            self.guarded(step, 4, lambda: self.check4(mixed, leg, pair))
        self.guarded(step, 5, self.check5)
        if baseline or leg_end:
            self.guarded(step, 6, lambda: self.check6(candidate_image))
        else:
            self.record(step, 6, ("na", "asked at the baseline and each leg's last step"))
        self.guarded(step, 7, self.check7)

    def execute(self, candidate_image: str, old_image: str) -> None:
        s, p = self.stack, self.pair
        new_stamp = p["candidate_stamp"]
        self.baseline()
        self.run_checks("baseline", new_stamp, False, "forward", True, candidate_image, baseline=True)
        os.makedirs(self.out, exist_ok=True)
        with open(os.path.join(self.out, "containers-baseline.log"), "w") as handle:
            handle.write(s.compose("logs", "--no-color", check=False).stdout)
        for count, replica in enumerate(reversed(REPLICAS), start=1):
            if count == 1:
                s.replace_pool(candidate_image, new_stamp)
            s.replace(replica, candidate_image, new_stamp)
            last = count == 3
            self.run_checks(f"forward-replace-{replica}", new_stamp, not last, "forward", last, candidate_image)
        if p["mode"] == "round-trip":
            for count, replica in enumerate(REPLICAS, start=1):
                if count == 1:
                    s.replace_pool(old_image, p["old_version"])
                s.replace(replica, old_image, p["old_version"])
                last = count == 3
                self.run_checks(f"back-replace-{replica}", new_stamp, not last, "back", last, candidate_image)

    def matrix_complete(self) -> bool:
        return all(set(per) == set(CHECKS) for per in self.results.values()) and bool(self.results)

    def write_reports(self, out: str) -> dict[int, bool]:
        os.makedirs(out, exist_ok=True)
        failed = {n for per in self.results.values() for n, (v, _) in per.items() if v == "fail"}
        lines = ["step | " + " | ".join(str(n) for n in CHECKS)] + [
            f"{step} | " + " | ".join(per.get(n, ("MISSING", ""))[0] for n in CHECKS) for step, per in self.results.items()]
        legs = ", ".join(self.results) or "none"
        lines += ["", f"mode={self.pair['mode']} candidate={self.pair['candidate_stamp']} old={self.pair.get('old_version', '-')}",
                  f"steps run: {legs}", "status-page reason: asserted"]
        with open(os.path.join(out, "roll-summary.txt"), "w") as handle:
            handle.write("\n".join(lines) + "\n")
        cases = []
        for step, per in self.results.items():
            for n, (verdict, detail) in per.items():
                body = f"<failure message={json.dumps(detail[:300])}/>" if verdict == "fail" else ("<skipped/>" if verdict == "na" else "")
                cases.append(f'<testcase classname="roll.{step}" name="check {n} {CHECKS[n]}">{body}</testcase>')
        with open(os.path.join(out, "roll-junit.xml"), "w") as handle:
            handle.write(f'<testsuite name="host-roll" tests="{len(cases)}">{"".join(cases)}</testsuite>\n')
        print("\n".join(lines))
        return {n: n in failed for n in CHECKS}


def read_pair_file(path: str) -> dict[str, str]:
    pair = {}
    with open(path) as pair_lines:
        for line in pair_lines.read().splitlines():
            if "=" in line:
                key, value = line.split("=", 1)
                pair[key] = value
    return pair


def collect_and_tear_down(run: Run, stack: Stack, args, candidate: str, workdir: str) -> None:
    os.makedirs(args.out, exist_ok=True)
    if run.results:
        run.write_reports(args.out)
    stack.compose("logs", "--no-color", check=False)
    with open(os.path.join(args.out, "containers.log"), "w") as handle:
        handle.write(stack.compose("logs", "--no-color", check=False).stdout)
    if not args.no_teardown:
        stack.compose("down", "-v", "--remove-orphans", check=False)
        sh(["docker", "rmi", "-f", candidate], check=False)
    shutil.rmtree(workdir, ignore_errors=True)


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--project")
    parser.add_argument("--pair-file")
    parser.add_argument("--out", default="roll-out")
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("--no-teardown", action="store_true")
    args = parser.parse_args(argv)
    if args.self_test:
        return self_test()
    if not args.project or not args.pair_file:
        parser.error("--project and --pair-file are required")
    pair = read_pair_file(args.pair_file)
    if pair.get("mode") == "none":
        print(f"roll harness: {pair.get('reason')}; no stack started")
        return 0
    if "BACKEND_IMAGE" not in os.environ:
        parser.error("BACKEND_IMAGE (the registry path of the backend image, no tag) must be set")
    workdir = tempfile.mkdtemp(prefix="roll-")
    candidate = f"reeve-roll-candidate:{args.project}"
    old_image = old_image_reference(os.environ["BACKEND_IMAGE"], pair)
    stack = Stack(args.project, workdir, dict.fromkeys(REPLICAS, old_image))
    stack.pool_stamp = pair["old_version"]
    run = Run(stack, pair, workdir)
    run.out = args.out
    code = 2
    try:
        env = dict(os.environ, ROLL_CANDIDATE_COMMIT=pair["candidate_commit"])
        sh([os.path.join(HERE, "build-candidate.sh"), candidate, pair["candidate_stamp"], pair["roll_from_arg"]], env=env, timeout=3000)
        sh(["docker", "pull", old_image], timeout=600)
        stack.prepare(accepts_unauthenticated_asks(pair["old_version"]))
        log(f"old side {pair['old_version']}: AcceptUnauthenticatedAsks={accepts_unauthenticated_asks(pair['old_version'])}")
        stack.compose("up", "-d", "--wait", "timescaledb", "redis", "registry", timeout=900)
        stack.compose("up", "-d", "--no-deps", *REPLICAS, timeout=900)
        if os.environ.get("ROLL_JOIN_NETWORK", "1") == "1":
            sh([os.path.join(REPO, "deploy", "e2e", "ci-join-network.sh"), f"{args.project}_default"])
        for index, replica in enumerate(REPLICAS):
            until(f"{replica} ready", lambda r=replica: stack.ready(r), 420)
        until("three active members", lambda: sum(1 for v in stack.members().values() if v[0] == "active") >= 3, 180)
        for replica in REPLICAS:
            stack.login(replica)
        stack.create_pool()
        run.execute(candidate, old_image)
        red = run.write_reports(args.out)
        failed = {n for n, bad in red.items() if bad}
        if not run.matrix_complete():
            print("roll harness: the step x check matrix is incomplete", file=sys.stderr)
            code = 2
        else:
            code = 1 if failed else 0
    except Fault as exc:
        print(f"roll harness: infrastructure fault: {exc}", file=sys.stderr)
        code = 2
    finally:
        collect_and_tear_down(run, stack, args, candidate, workdir)
    return code


def self_test_plugin_templates(failures: list[str]) -> None:
    for plugin, fields in (("switch.json", {}), (WORKLOAD_TEMPLATE, {"__PLUGIN_TYPE_ID__": "x"}),
                           (NATIVE_TEMPLATE, {"__SDK_VERSION__": "1.0.0"})):
        text = open(os.path.join(HERE, "plugins", plugin)).read()
        for key, value in dict(fields, __VERSION__="1.0.0", __SHA256__="0" * 64).items():
            text = text.replace(key, value)
        if "__" in text:
            failures.append(f"{plugin} keeps a placeholder")
        json.loads(text)


def self_test_redis_probe(failures: list[str]) -> None:
    probe = Stack("t", UNUSED_WORKDIR, dict.fromkeys(REPLICAS, "i"))
    probe.secret_env = {"ROLL_SECRET_REDIS_PASSWORD": "sentinel-redis-password"}
    formed: list[list[str]] = []
    real_run = subprocess.run

    def fake_run(args, **kwargs):
        formed.append(list(args))
        code = 1 if FAKE_REPLY[0] == "error" else 0
        return subprocess.CompletedProcess(args, code, "OK\n", "NOAUTH Authentication required.")

    FAKE_REPLY = ["ok"]
    subprocess.run = fake_run
    try:
        probe.redis("--scan", "--pattern", "k:*")
        FAKE_REPLY[0] = "error"
        try:
            probe.redis("EVAL", "return 1", "0")
            failures.append("an error reply of Redis did not fault the step")
        except Fault as exc:
            if "sentinel-redis-password" in str(exc):
                failures.append("the fault text carries the Redis password")
    finally:
        subprocess.run = real_run
    if not formed:
        failures.append("Stack.redis ran no command")
    for command in formed:
        if "sentinel-redis-password" in " ".join(command):
            failures.append("the Redis password is on the command line")
    tails = [command[command.index("-c") + 2:] for command in formed if "-c" in command]
    if tails != [["redis-cli", "--scan", "--pattern", "k:*"], ["redis-cli", "EVAL", "return 1", "0"]]:
        failures.append(f"the arguments after the Redis script are not redis-cli and the caller's arguments: {tails!r}")
    scripts = [command[command.index("-c") + 1] for command in formed if "-c" in command]
    if scripts:
        check_redis_script_runs(scripts[0], failures)


def self_test_call_ok(failures: list[str]) -> None:
    refusing = Stack("t", UNUSED_WORKDIR, {})
    refusing.call = lambda *args, **kwargs: (400, {"title": "refused"})
    try:
        refusing.call_ok("backend", "PUT", "/x", {})
        failures.append("a 400 answer was taken as success")
    except Fault:
        pass
    accepting = Stack("t", UNUSED_WORKDIR, {})
    accepting.call = lambda *args, **kwargs: (200, {"ok": True})
    try:
        if accepting.call_ok("backend", "PUT", "/x", {}) != {"ok": True}:
            failures.append("a 200 answer lost its body")
    except Fault:
        failures.append("a 200 answer was taken as a fault")


def self_test_pool_step(failures: list[str]) -> None:
    workdir = tempfile.mkdtemp()
    try:
        stack = Stack("t", workdir, dict.fromkeys(REPLICAS, "old-image"))
        stack.prepare(False)
        with open(stack.pool_token_file) as handle:
            token = handle.read().strip()
        if re.fullmatch(r"rpt_[A-Za-z0-9_-]{43}", token) is None:
            failures.append("the pool token file does not hold a pool token")
        if not os.stat(stack.pool_token_file).st_mode & 0o004:
            failures.append("the pool token file is not readable by the pool's user")
        seen: list[tuple[list[str], dict]] = []
        real_run = subprocess.run

        def fake_run(args, **kwargs):
            seen.append((list(args), kwargs.get("env") or {}))
            return subprocess.CompletedProcess(args, 0, "", "")

        subprocess.run = fake_run
        try:
            stack.replace_pool("new-image", "1.4.1+roll.1")
        finally:
            subprocess.run = real_run
        if len(seen) != 1:
            failures.append(f"replacing the pool ran {len(seen)} commands, not one")
            return
        command, env = seen[0]
        if command[-5:] != ["up", "-d", "--no-deps", "--force-recreate", POOL_SERVICE]:
            failures.append(f"the pool is not recreated alone: {command[-5:]!r}")
        if env.get("ROLL_POOL_IMAGE") != "new-image" or env.get("ROLL_POOL_TOKEN_FILE") != stack.pool_token_file:
            failures.append("the pool's image and token file do not reach Compose")
        if env.get("REEVE_POOL_GATEWAY_URL") != "http://balancer:8080":
            failures.append("the pool does not dial the balancer, so an old backend would refuse a new-build pool until the last step")
        if env.get("ROLL_IMAGE_1") != "old-image":
            failures.append("replacing the pool changed a replica's image")
    finally:
        shutil.rmtree(workdir, ignore_errors=True)


def self_test_build_stamp(failures: list[str]) -> None:
    cases = (("1.4.1+roll.3", "1.4.1+roll.3", True), ("1.4.1+roll.3.abc", "1.4.1+roll.3", True), ("1.4.1+roll.3+abc", "1.4.1+roll.3", True),
             ("1.4.0+abc", "1.4.0", True), ("1.4.0", "1.4.0", True), ("1.4.0+roll.9", "1.4.0", False),
             ("1.4.1+roll.31", "1.4.1+roll.3", False), ("1.4.01", "1.4.0", False), ("1.4.0", "1.4.1+roll.3", False))
    for build, stamp, expected in cases:
        if build_is(build, stamp) != expected:
            failures.append(f"build {build!r} against stamp {stamp!r} should be {expected}")


def self_test() -> int:
    failures = []
    run = Run(Stack("t", UNUSED_WORKDIR, {}), {"mode": "forward-only", "candidate_stamp": "1.0.0+roll.1", "old_version": "0.9.0"}, UNUSED_WORKDIR)
    run.record("s", 1, (True, "x"))
    if run.matrix_complete():
        failures.append("an incomplete matrix was reported complete")
    for n in CHECKS:
        run.record("s", n, (True, "x") if n != 3 else ("na", "x"))
    if not run.matrix_complete():
        failures.append("a complete matrix was reported incomplete")
    layer = tar_layer("a.wasm", b"\0asm")
    if tarfile.open(fileobj=io.BytesIO(layer)).getnames() != ["a.wasm"]:
        failures.append("the plugin layer does not hold the module")
    self_test_plugin_templates(failures)
    if old_image_reference("r/b", {"old_tag": "v1.1.0", "old_version": "1.1.0"}) != "r/b:1.1.0":
        failures.append("the old image reference is not the version without the v")
    self_test_redis_probe(failures)
    self_test_call_ok(failures)
    self_test_pool_step(failures)
    self_test_build_stamp(failures)
    for version, expected in (("1.0.0", True), ("1.0.1", True), ("1.0.2", False), ("1.1.0-rc.1", False), ("2.0.0+roll.3", False)):
        if accepts_unauthenticated_asks(version) != expected:
            failures.append(f"an old side of {version} should accept unauthenticated Asks: {expected}")
    for failure in failures:
        print(f"roll self-test FAIL: {failure}", file=sys.stderr)
    print(f"roll self-test: {'FAILED' if failures else 'passed'}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
