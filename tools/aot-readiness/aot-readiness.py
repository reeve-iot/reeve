#!/usr/bin/env python3
"""NativeAOT readiness report for Reeve.Api (docs/development/backend-projects.md, "NativeAOT readiness report").

publish  publishes Reeve.Api with PublishAot, counts the distinct IL trim and AOT warnings and groups them by the
         assembly they come from. Exit 0 when a native binary was produced, 1 when the publish failed.
start    starts a published binary against TimescaleDB and Redis, waits until it answers on HTTP or exits, and
         reports the outcome and the first exception. Exit 0 whatever the binary did, 64 on bad input.

Both write Markdown to <report>/summary-*.md, to stdout and, in GitHub Actions, to the job summary.

Usage:
    tools/aot-readiness/aot-readiness.py publish [--report DIR] [--output DIR]
    tools/aot-readiness/aot-readiness.py start [--report DIR] [--binary PATH] [--database CS] [--redis CS]
    tools/aot-readiness/aot-readiness.py --self-test
"""

from __future__ import annotations

import argparse
import collections
import glob
import os
import re
import secrets
import signal
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from dataclasses import dataclass

REPO_ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
PROJECT = "backend/src/Reeve.Api/Reeve.Api.csproj"
RUNTIME = "linux-x64"
DEFAULT_REPORT = os.path.join(REPO_ROOT, "artifacts", "aot-readiness")
DEFAULT_DATABASE = "Host=127.0.0.1;Port=5432;Database=reeve;Username=reeve;Password=reeve"
DEFAULT_REDIS = "127.0.0.1:6379"
FRAMEWORK_PACKS = ("microsoft.netcore.app.runtime.", "microsoft.aspnetcore.app.runtime.", "microsoft.dotnet.ilcompiler")

WARNING = re.compile(
    r"^(?P<location>.*?):\s+(?:(?:Trim|AOT) analysis )?warning (?P<code>IL\d{4}):\s*(?P<message>.*?)(?:\s+\[[^\]]+\])?\s*$"
)
LOCATION_PATH = re.compile(r"^(?P<path>.+?)(?:\(\d+(?:,\d+)*\))?$")
MEMBER = re.compile(r"^(?P<member>[A-Za-z_<][^\s(:']*)[(:]")
EXCEPTION = re.compile(r"(?P<type>\b[A-Za-z_][\w.]*\.[A-Z]\w*(?:Exception|Error)\b): (?P<message>.*)$")
STACK_FRAME = re.compile(r"^\s+(?:at |---|-->)")
ANALYZER_LOCATION = re.compile(r"\(\d+,\d+(?:,\d+,\d+)?\)$")
STAGES = ("ilc", "analyzer")


@dataclass(frozen=True)
class ILWarning:
    code: str
    location: str
    message: str

    @property
    def text(self) -> str:
        return f"{self.location}: warning {self.code}: {self.message}"

    @property
    def stage(self) -> str:
        return "analyzer" if ANALYZER_LOCATION.search(self.location) else "ilc"


@dataclass(frozen=True)
class Origin:
    name: str
    kind: str


def parse_warnings(lines: list[str]) -> list[ILWarning]:
    found: dict[str, ILWarning] = {}
    for line in lines:
        match = WARNING.match(line.rstrip("\n"))
        if not match:
            continue
        warning = ILWarning(match["code"], match["location"].strip(), match["message"].strip())
        found.setdefault(warning.text, warning)
    return sorted(found.values(), key=lambda w: w.text)


def read_ilc_inputs(rsp_path: str) -> dict[str, str]:
    assemblies: dict[str, str] = {}
    with open(rsp_path, encoding="utf-8") as handle:
        for raw in handle:
            line = raw.strip()
            if line.startswith("-r:"):
                path = line[3:]
            elif line and not line.startswith("-") and not line.startswith("@"):
                path = line
            else:
                continue
            path = path.strip('"')
            if path.endswith(".dll"):
                assemblies.setdefault(os.path.basename(path)[:-4], path)
    return assemblies


def assembly_kind(path: str, repo_root: str) -> str:
    normalized = path.replace("\\", "/").lower()
    if os.path.abspath(path).startswith(repo_root + os.sep) and "/.nuget/" not in normalized:
        return "host"
    if any(pack in normalized for pack in FRAMEWORK_PACKS):
        return "framework"
    return "package"


def nearest_project(path: str, repo_root: str) -> str | None:
    directory = os.path.dirname(os.path.abspath(path))
    while directory.startswith(repo_root + os.sep):
        try:
            projects = sorted(name for name in os.listdir(directory) if name.endswith(".csproj"))
        except OSError:
            projects = []
        if projects:
            return projects[0][: -len(".csproj")]
        directory = os.path.dirname(directory)
    return None


def longest_prefix(name: str, assemblies: dict[str, str]) -> str | None:
    best = None
    for assembly in assemblies:
        if (name == assembly or name.startswith(assembly + ".")) and (best is None or len(assembly) > len(best)):
            best = assembly
    return best


def attribute(warning: ILWarning, assemblies: dict[str, str], repo_root: str) -> Origin:
    path = LOCATION_PATH.match(warning.location)["path"]
    if os.path.isabs(path) and os.path.abspath(path).startswith(repo_root + os.sep):
        project = nearest_project(path, repo_root)
        if project:
            return Origin(project, "host")
    for segment in path.replace("\\", "/").split("/"):
        if segment in assemblies:
            return Origin(segment, assembly_kind(assemblies[segment], repo_root))
    member = MEMBER.match(warning.message)
    if member:
        assembly = longest_prefix(member["member"], assemblies)
        if assembly:
            return Origin(assembly, assembly_kind(assemblies[assembly], repo_root))
        return Origin(".".join(member["member"].split(".")[:2]), "unresolved")
    return Origin("(no member)", "unresolved")


def warnings_summary(warnings: list[ILWarning], origins: list[Origin], publish_exit: int, binary: str | None,
                     elapsed: float) -> str:
    out = ["## NativeAOT readiness: publish", ""]
    if binary:
        size = os.path.getsize(binary) / (1024 * 1024)
        out.append(f"Native binary produced: `{os.path.basename(binary)}`, {size:.0f} MiB, in {elapsed / 60:.1f} min.")
    else:
        out.append(f"**The publish failed** (exit {publish_exit}) after {elapsed / 60:.1f} min; no native binary.")
    totals = collections.Counter(w.stage for w in warnings)
    out += [
        "",
        f"**{totals['ilc']} distinct IL warnings from the AOT compiler (ILC)**, {totals['analyzer']} from the trim and "
        "AOT analyzers while compiling the host projects. The analyzers read host source only, including code ILC "
        "later drops as unreachable, so they overlap ILC's warnings for host call sites.",
        "",
        "| Code | ILC | Analyzers |",
        "|---|---:|---:|",
    ]
    by_code: dict[str, collections.Counter] = collections.defaultdict(collections.Counter)
    for warning in warnings:
        by_code[warning.code][warning.stage] += 1
    for code, counts in sorted(by_code.items(), key=lambda item: (-item[1]["ilc"], -item[1]["analyzer"], item[0])):
        out.append(f"| {code} | {counts['ilc']} | {counts['analyzer']} |")
    out += ["", "| Origin | Kind | ILC | Analyzers | Most frequent ILC codes |", "|---|---|---:|---:|---|"]
    grouped: dict[Origin, dict[str, collections.Counter]] = collections.defaultdict(
        lambda: {stage: collections.Counter() for stage in STAGES})
    for warning, origin in zip(warnings, origins):
        grouped[origin][warning.stage][warning.code] += 1
    for origin, stages in sorted(grouped.items(), key=lambda item: (-item[1]["ilc"].total(),
                                                                    -item[1]["analyzer"].total(), item[0].name)):
        top = stages["ilc"].most_common(4)
        listed = ", ".join(f"{code} {count}" for code, count in top)
        if len(stages["ilc"]) > len(top):
            listed += ", …"
        out.append(f"| {origin.name} | {origin.kind} | {stages['ilc'].total()} | {stages['analyzer'].total()} | {listed} |")
    return "\n".join(out) + "\n"


def write_summary(report: str, name: str, markdown: str) -> None:
    os.makedirs(report, exist_ok=True)
    with open(os.path.join(report, name), "w", encoding="utf-8") as handle:
        handle.write(markdown)
    step_summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if step_summary:
        with open(step_summary, "a", encoding="utf-8") as handle:
            handle.write(markdown + "\n")
    print(markdown)


def publish(args: argparse.Namespace) -> int:
    report = os.path.abspath(args.report)
    output = os.path.abspath(args.output or os.path.join(report, "publish"))
    os.makedirs(report, exist_ok=True)
    log = os.path.join(report, "publish-warnings.log")
    command = [
        "dotnet", "publish", os.path.join(REPO_ROOT, PROJECT),
        "-c", "Release", "-r", RUNTIME, "-o", output,
        "-p:PublishAot=true", "-p:TrimmerSingleWarn=false",
        "-p:WarningsAsErrors=", "-p:TreatWarningsAsErrors=false",
        f"-flp:warningsonly;verbosity=minimal;logfile={log}",
    ]
    started = time.monotonic()
    print("+ " + " ".join(command), flush=True)
    publish_exit = subprocess.run(command, cwd=REPO_ROOT).returncode
    elapsed = time.monotonic() - started

    with open(log, encoding="utf-8", errors="replace") as handle:
        warnings = parse_warnings(handle.readlines())
    rsps = glob.glob(os.path.join(REPO_ROOT, "backend/src/Reeve.Api/obj/Release/*", RUNTIME, "native/Reeve.Api.ilc.rsp"))
    assemblies = read_ilc_inputs(max(rsps, key=os.path.getmtime)) if rsps else {}
    origins = [attribute(w, assemblies, REPO_ROOT) for w in warnings]
    with open(os.path.join(report, "il-warnings.txt"), "w", encoding="utf-8") as handle:
        for warning, origin in zip(warnings, origins):
            handle.write(f"{origin.name}\t{origin.kind}\t{warning.stage}\t{warning.text}\n")

    binary = os.path.join(output, "Reeve.Api")
    produced = publish_exit == 0 and os.path.isfile(binary)
    write_summary(report, "summary-publish.md",
                  warnings_summary(warnings, origins, publish_exit, binary if produced else None, elapsed))
    return 0 if produced else 1


def first_exception(lines: list[str]) -> list[str]:
    for index, line in enumerate(lines):
        if EXCEPTION.search(line):
            block = [line.rstrip()]
            for following in lines[index + 1:]:
                if not STACK_FRAME.match(following) or len(block) >= 25:
                    break
                block.append(following.rstrip())
            return block
    return []


def startup_environment(port: int, database: str, redis: str) -> dict[str, str]:
    env = dict(os.environ)
    env.update({
        "ASPNETCORE_ENVIRONMENT": "Production",
        "ASPNETCORE_URLS": f"http://127.0.0.1:{port}",
        "REPLICA_ID": "aot-readiness",
        "ConnectionStrings__PrimaryDatabase": database,
        "Redis__ConnectionString": redis,
        "Cluster__Redis__ConnectionString": redis,
        "Cluster__Redis__AskAuthenticationKey": secrets.token_urlsafe(48),
        "Authentication__Jwt__SigningKey": secrets.token_urlsafe(48),
        "Authentication__Oidc__StateSigningKey": secrets.token_urlsafe(48),
        "BootstrapAdmin__InitialPassword": secrets.token_urlsafe(18) + "!9a",
    })
    return env


def http_status(url: str) -> int | None:
    try:
        with urllib.request.urlopen(url, timeout=2) as response:
            return response.status
    except urllib.error.HTTPError as error:
        return error.code
    except (urllib.error.URLError, OSError):
        return None


def describe_exit(code: int) -> str:
    if code < 0:
        try:
            return f"killed by {signal.Signals(-code).name}"
        except ValueError:
            return f"killed by signal {-code}"
    return f"exit code {code}"


def start(args: argparse.Namespace) -> int:
    report = os.path.abspath(args.report)
    binary = os.path.abspath(args.binary or os.path.join(report, "publish", "Reeve.Api"))
    if not os.access(binary, os.X_OK):
        print(f"aot-readiness: {binary} is not an executable; run the publish step first", file=sys.stderr)
        return 64
    os.makedirs(report, exist_ok=True)
    log_path = os.path.join(report, "startup.log")
    base = f"http://127.0.0.1:{args.port}"
    env = startup_environment(args.port, args.database, args.redis)

    started = time.monotonic()
    with open(log_path, "w", encoding="utf-8") as log:
        process = subprocess.Popen([binary], cwd=os.path.dirname(binary), env=env, stdout=log,
                                   stderr=subprocess.STDOUT)
        live = None
        while time.monotonic() - started < args.timeout and process.poll() is None:
            live = http_status(f"{base}/health/live")
            if live is not None:
                break
            time.sleep(0.5)
        elapsed = time.monotonic() - started
        ready = http_status(f"{base}/health/ready") if live is not None else None
        exit_code = process.poll()
        if exit_code is None:
            process.send_signal(signal.SIGTERM)
            try:
                process.wait(timeout=30)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()

    with open(log_path, encoding="utf-8", errors="replace") as handle:
        lines = handle.readlines()
    if live is not None:
        outcome = f"**Listening** after {elapsed:.1f} s: `/health/live` {live}, `/health/ready` {ready}."
    elif exit_code is not None:
        outcome = f"**Exited at startup** after {elapsed:.1f} s ({describe_exit(exit_code)})."
    else:
        outcome = f"**No answer within {args.timeout} s** and still running; stopped by the report."
    out = ["## NativeAOT readiness: startup", "", f"`{os.path.basename(binary)}`: {outcome}", ""]
    exception = first_exception(lines)
    if exception:
        out += ["First exception in the output:", "", "```text", *exception, "```", ""]
    elif live is None:
        out += ["No exception in the output. Last lines:", "", "```text", *[l.rstrip() for l in lines[-20:]], "```", ""]
    write_summary(report, "summary-startup.md", "\n".join(out))
    return 0


def self_test() -> int:
    failures: list[str] = []

    def check(name: str, actual, expected) -> None:
        if actual != expected:
            failures.append(f"{name}: expected {expected!r}, got {actual!r}")

    with tempfile.TemporaryDirectory() as scratch:
        repo = os.path.join(scratch, "repo")
        project_dir = os.path.join(repo, "backend", "src", "Reeve.Infrastructure")
        os.makedirs(os.path.join(project_dir, "Auth"))
        open(os.path.join(project_dir, "Reeve.Infrastructure.csproj"), "w").close()
        packages = os.path.join(scratch, ".nuget", "packages")
        assemblies = {
            "Reeve.Infrastructure": os.path.join(project_dir, "obj", "Reeve.Infrastructure.dll"),
            "Npgsql": os.path.join(packages, "npgsql", "10.0.0", "lib", "Npgsql.dll"),
            "Npgsql.EntityFrameworkCore.PostgreSQL": os.path.join(packages, "npgsql.efcore", "lib", "Npgsql.EntityFrameworkCore.PostgreSQL.dll"),
            "Swashbuckle.AspNetCore.SwaggerGen": os.path.join(packages, "swashbuckle", "lib", "Swashbuckle.AspNetCore.SwaggerGen.dll"),
            "System.Text.Json": os.path.join(packages, "microsoft.netcore.app.runtime.linux-x64", "lib", "System.Text.Json.dll"),
        }
        rsp = os.path.join(scratch, "Reeve.Api.ilc.rsp")
        with open(rsp, "w") as handle:
            handle.write(f"{assemblies['Reeve.Infrastructure']}\n-o:out.o\n--targetos:linux\n")
            handle.write("".join(f"-r:{path}\n" for name, path in assemblies.items() if name != "Reeve.Infrastructure"))
        check("rsp inputs", read_ilc_inputs(rsp), assemblies)

        source = os.path.join(project_dir, "Auth", "Service.cs")
        lines = [
            f"{source}(164): Trim analysis warning IL2026: Reeve.Infrastructure.Auth.Service.Run(): Using member 'X' [{repo}/Reeve.Api.csproj]\n",
            f"{source}(164): Trim analysis warning IL2026: Reeve.Infrastructure.Auth.Service.Run(): Using member 'X' [{repo}/Reeve.Api.csproj]\n",
            f"{source}(12,5): warning IL3050: Using member 'Y' which has 'RequiresDynamicCodeAttribute'. [{repo}/Reeve.Infrastructure.csproj]\n",
            "ILC : AOT analysis warning IL3050: Npgsql.EntityFrameworkCore.PostgreSQL.Query.Visitor.Visit(Expression): Using member 'Z' [p]\n",
            "ILC : Trim analysis warning IL2026: Npgsql.Internal.TypeMapping.Resolve(): Using member 'Z' [p]\n",
            "/_/src/Swashbuckle.AspNetCore.SwaggerGen/Ext.cs(80): AOT analysis warning IL3050: Microsoft.Extensions.DependencyInjection.Ext.Resolve(): Using member 'W' [p]\n",
            "ILC : Trim analysis warning IL2104: Assembly 'Unknown.Lib' produced trim warnings. [p]\n",
            "ILC : Trim analysis warning IL2026: Other.Lib.Type.M(): Using member 'Q' [p]\n",
            "warning NU1903: Package has a known vulnerability [p]\n",
            "CSC : warning SYSLIB1104: not an IL warning [p]\n",
        ]
        warnings = parse_warnings(lines)
        check("distinct IL warnings", len(warnings), 7)
        origins = {w.message.split(":")[0]: attribute(w, assemblies, repo) for w in warnings}
        check("host from source path", origins["Reeve.Infrastructure.Auth.Service.Run()"], Origin("Reeve.Infrastructure", "host"))
        check("host from analyzer path", origins["Using member 'Y' which has 'RequiresDynamicCodeAttribute'."], Origin("Reeve.Infrastructure", "host"))
        check("longest assembly prefix", origins["Npgsql.EntityFrameworkCore.PostgreSQL.Query.Visitor.Visit(Expression)"], Origin("Npgsql.EntityFrameworkCore.PostgreSQL", "package"))
        check("shorter assembly prefix", origins["Npgsql.Internal.TypeMapping.Resolve()"], Origin("Npgsql", "package"))
        check("source link path wins over namespace", origins["Microsoft.Extensions.DependencyInjection.Ext.Resolve()"], Origin("Swashbuckle.AspNetCore.SwaggerGen", "package"))
        check("no member", origins["Assembly 'Unknown.Lib' produced trim warnings."], Origin("(no member)", "unresolved"))
        check("unknown assembly", origins["Other.Lib.Type.M()"], Origin("Other.Lib", "unresolved"))
        check("analyzer stage", [w.stage for w in warnings if w.message.startswith("Using member 'Y'")], ["analyzer"])
        check("ilc stage with source line", [w.stage for w in warnings if w.message.startswith("Reeve.Infrastructure")], ["ilc"])
        check("framework kind", assembly_kind(assemblies["System.Text.Json"], repo), "framework")

    output = [
        "[10:00:00 INF] Starting\n",
        "[10:00:01 FTL] Host terminated unexpectedly\n",
        "System.InvalidOperationException: Reflection-based serialization has been disabled.\n",
        "   at System.Text.Json.JsonSerializerOptions.Configure()\n",
        " ---> System.NotSupportedException: inner\n",
        "   at Reeve.Api.Program.Main()\n",
        "[10:00:01 INF] Shutting down\n",
        "System.ArgumentException: later\n",
    ]
    check("first exception", first_exception(output), [
        "System.InvalidOperationException: Reflection-based serialization has been disabled.",
        "   at System.Text.Json.JsonSerializerOptions.Configure()",
        " ---> System.NotSupportedException: inner",
        "   at Reeve.Api.Program.Main()",
    ])
    check("unhandled exception", first_exception(["Unhandled exception. System.TypeInitializationException: boom\n"]),
          ["Unhandled exception. System.TypeInitializationException: boom"])
    check("no exception", first_exception(["[10:00:00 INF] Now listening on: http://127.0.0.1:18080\n"]), [])
    check("signal exit", describe_exit(-6), "killed by SIGABRT")

    for failure in failures:
        print(f"aot-readiness self-test FAIL: {failure}", file=sys.stderr)
    print(f"aot-readiness self-test: {'FAILED' if failures else 'passed'} ({len(failures)} failure(s))")
    return 1 if failures else 0


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--self-test", action="store_true")
    commands = parser.add_subparsers(dest="command")
    publish_parser = commands.add_parser("publish")
    publish_parser.add_argument("--report", default=DEFAULT_REPORT)
    publish_parser.add_argument("--output")
    start_parser = commands.add_parser("start")
    start_parser.add_argument("--report", default=DEFAULT_REPORT)
    start_parser.add_argument("--binary")
    start_parser.add_argument("--database", default=os.environ.get("REEVE_AOT_DATABASE", DEFAULT_DATABASE))
    start_parser.add_argument("--redis", default=os.environ.get("REEVE_AOT_REDIS", DEFAULT_REDIS))
    start_parser.add_argument("--port", type=int, default=18080)
    start_parser.add_argument("--timeout", type=int, default=180)
    args = parser.parse_args(argv)
    if args.self_test:
        return self_test()
    if args.command == "publish":
        return publish(args)
    if args.command == "start":
        return start(args)
    parser.print_usage(sys.stderr)
    return 64


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
