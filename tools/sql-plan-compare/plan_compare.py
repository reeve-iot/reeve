#!/usr/bin/env python3
"""Compare the plans of an old and a new statement against the shared plan dataset.

Each statement runs N times under EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON), old and new interleaved,
every run inside a transaction that is rolled back (so a write leaves no trace), once with
plan_cache_mode=force_custom_plan and once with force_generic_plan, so runtime chunk exclusion is
checked the way a parameterised driver command meets it. The report puts the two side by side and
flags a new Seq Scan on a large relation, more chunks touched, more buffers, more temp blocks and a
slower median beyond the run-to-run noise of the runs themselves (planning counts in custom mode).
The tool refuses to run when the container's planner settings differ from the source database's, and when the
two statements do not return the same rows.

Usage:
    tools/sql-plan-compare/plan_compare.py --old old.sql --new new.sql --old-params '["a", 5]'
    tools/sql-plan-compare/plan_compare.py --self-test     # inject slowdowns, prove each is flagged

Exit status: 0 no regression, 1 a regression flag, 2 usage, environment, equivalence or database error.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import re
import statistics
import subprocess
import sys
from collections import Counter

MODES = ("custom", "generic")
CHUNK_RE = re.compile(r"^_hyper_(\d+)_\d+_chunk$")
CHUNK_INDEX_RE = re.compile(r"^(?:_hyper_\d+_\d+_chunk_|\d+_)")
DBTYPE_TO_PG = {
    "Guid": "uuid", "Int16": "int2", "Int32": "int4", "Int64": "int8", "Boolean": "bool",
    "String": "text", "Double": "float8", "Single": "float4", "Decimal": "numeric",
    "DateTimeOffset": "timestamptz", "Date": "date", "DateTime": "timestamptz", "DateTime2": "timestamp",
}
WRITERS = {"ModifyTable"}
DEFAULT_SETTINGS = os.path.join(os.environ.get("REEVE_PLAN_DATA_DIR", os.path.expanduser("~/datasets/reeve-plan")), "planner-settings.tsv")
SHOWN_SETTINGS = ("random_page_cost", "effective_cache_size", "work_mem", "jit", "max_parallel_workers_per_gather", "plan_cache_mode")


ROLE_SETTINGS = """select '@role:' || r.rolname || ':' || case when s.setdatabase = 0 then '*' else 'db' end || ':' || split_part(c, '=', 1) as key,
       substr(c, strpos(c, '=') + 1) as value
  from pg_db_role_setting s join pg_roles r on r.oid = s.setrole cross join unnest(s.setconfig) c
 where s.setrole <> 0 and s.setdatabase in (0, (select oid from pg_database where datname = current_database()))"""


class ToolError(Exception):
    pass




EF_PARAM = re.compile(r"^--\s*(@\w+)=")
EF_SUFFIX = re.compile(r"\s*\((\w+)\s*=([^)]*)\)")
CTE_NAME = "CTE Name"
NODE_TYPE = "Node Type"
SHARED_HIT_BLOCKS = "Shared Hit Blocks"
RELATION_NAME = "Relation Name"
ACTUAL_LOOPS = "Actual Loops"
SEQ_SCAN = "Seq Scan"
NEW_SEQ_SCAN = "new Seq Scan"


def _read_quoted_parameter_value(rest: str, line: str) -> tuple[str, str]:
    i, chars = 1, []
    while i < len(rest):
        if rest[i] == "'":
            if rest[i + 1:i + 2] == "'":
                chars.append("'")
                i += 2
                continue
            break
        chars.append(rest[i])
        i += 1
    else:
        raise ToolError(f"unterminated parameter value: {line}")
    return "".join(chars), rest[i + 1:]


def _read_bare_parameter_value(rest: str, line: str) -> tuple[str | None, str]:
    m2 = re.match(r"(\S+)", rest)
    if not m2:
        raise ToolError(f"cannot read the parameter line: {line}")
    return (None if m2.group(1) == "NULL" else m2.group(1)), rest[m2.end():]


def _read_parameter_db_type(rest: str, line: str) -> str | None:
    db_type = None
    while rest.strip():
        sm = EF_SUFFIX.match(rest)
        if not sm:
            raise ToolError(f"cannot read the parameter line (unknown suffix {rest.strip()!r}): {line}")
        if sm.group(1) == "DbType":
            db_type = sm.group(2).strip()
        rest = rest[sm.end():]
    return db_type


def parse_ef_parameter(line: str) -> tuple[str, str | None, str | None] | None:
    """Parse `-- @name='value' (Size = 64) (DbType = Guid)` into (name, value or None for NULL, DbType)."""
    m = EF_PARAM.match(line)
    if not m:
        return None
    rest = line[m.end():].strip()
    if rest.startswith("'"):
        value, rest = _read_quoted_parameter_value(rest, line)
    else:
        value, rest = _read_bare_parameter_value(rest, line)
    db_type = _read_parameter_db_type(rest, line)
    if db_type == "Object" or (value is not None and value.startswith("{") and value.endswith("}")):
        raise ToolError(f"array or object parameter {m.group(1)} cannot be read from ToQueryString; pass JSON params and types")
    return m.group(1), value, db_type


def parse_statement(text: str, params: list | None, types: list | None) -> dict:
    """Return {sql, params, types} with every placeholder in `$n` form.

    Accepts the command text as sent to the server ($1, $2 ...) with `params` given as a JSON array,
    or the output of EF Core's ToQueryString (`-- @name='value' (DbType = Guid)` lines, `@name` in the
    text), which is rewritten to `$n` and carries its own parameters.
    """
    names: list[str] = []
    values: list = []
    pg_types: list[str | None] = []
    body: list[str] = []
    for line in text.splitlines():
        parsed = parse_ef_parameter(line)
        if parsed:
            names.append(parsed[0])
            values.append(parsed[1])
            pg_types.append(DBTYPE_TO_PG.get(parsed[2] or ""))
        else:
            body.append(line)
    sql = "\n".join(body).strip().rstrip(";")
    if names:
        for i, name in enumerate(names, 1):
            sql = re.sub(re.escape(name) + r"\b", f"${i}", sql)
        return {"sql": sql, "params": values, "types": pg_types}
    return {"sql": sql, "params": params or [], "types": types or [None] * len(params or [])}


def literal(value) -> str:
    if value is None:
        return "NULL"
    if isinstance(value, bool):
        return "'true'" if value else "'false'"
    if isinstance(value, (list, tuple)):
        inner = ",".join("NULL" if v is None else '"' + str(v).replace("\\", "\\\\").replace('"', '\\"') + '"' for v in value)
        return literal("{" + inner + "}")
    return "'" + str(value).replace("'", "''") + "'"




class Database:
    def __init__(self, container: str, dbname: str, timeout_ms: int) -> None:
        self.container, self.dbname, self.timeout_ms = container, dbname, timeout_ms

    def psql(self, script: str) -> str:
        cmd = ["docker", "exec", "-i", self.container, "psql", "-X", "-q", "-A", "-t", "-v", "ON_ERROR_STOP=1",
               "-U", "postgres", "-d", self.dbname]
        proc = subprocess.run(cmd, input=script, text=True, capture_output=True)
        if proc.returncode != 0:
            raise ToolError(f"psql failed in container {self.container}: {proc.stderr.strip() or proc.stdout.strip()}")
        return proc.stdout

    def catalog(self) -> dict:
        """Hypertable names by id and the estimated rows of every relation, to size a scan."""
        out = self.psql("""
select json_build_object(
  'hypertables', (select coalesce(json_object_agg(id, schema_name || '.' || table_name), '{}'::json) from _timescaledb_catalog.hypertable),
  'rows', (select json_object_agg(n.nspname || '.' || c.relname, greatest(c.reltuples, 0)) from pg_class c
           join pg_namespace n on n.oid = c.relnamespace where c.relkind in ('r', 'm', 'p') and n.nspname !~ '^pg_'))
""")
        return json.loads(out)

    def environment(self, settings_path: str) -> list[str]:
        """Refuse a container whose planner settings or locale differ from the recorded source ones."""
        try:
            with open(settings_path, encoding="utf-8") as f:
                recorded = [line.rstrip("\n").split("\t") for line in f if line.strip()]
        except OSError as e:
            raise ToolError(f"no recorded source settings ({e}); rebuild the dataset with build-dataset.sh") from e
        gucs = {r[0]: r[1] for r in recorded if not r[0].startswith("@")}
        names = ",".join("'" + n.replace("'", "''") + "'" for n in gucs)
        out = self.psql(f"""select 'guc' || E'\\t' || n || E'\\t' || coalesce(current_setting(n, true), '<missing>') from unnest(array[{names}]) as n
union all select '@encoding' || E'\\t' || pg_encoding_to_char(encoding) from pg_database where datname = current_database()
union all select '@datcollate' || E'\\t' || datcollate from pg_database where datname = current_database()
union all select '@datctype' || E'\\t' || datctype from pg_database where datname = current_database()
union all select '@datlocprovider' || E'\\t' || datlocprovider::text from pg_database where datname = current_database()
union all select '@datlocale' || E'\\t' || coalesce(datlocale, '') from pg_database where datname = current_database()
union all select '@rolesettings' || E'\\t' || count(*) from ({ROLE_SETTINGS}) r
union all select key || E'\\t' || value from ({ROLE_SETTINGS}) r;
""")
        actual: dict[str, str] = {}
        for line in out.splitlines():
            parts = line.split("\t")
            actual[parts[1] if parts[0] == "guc" else parts[0]] = parts[-1] if len(parts) > 1 else ""
        expected = {**gucs, **{r[0]: (r[1] if len(r) > 1 else "") for r in recorded if r[0].startswith("@")}}
        diffs = [f"{k}: source {v!r}, container {actual.get(k)!r}" for k, v in expected.items() if actual.get(k) != v]
        if diffs:
            raise ToolError("the container plans differently from the source database; rebuild it with build-dataset.sh\n  " + "\n  ".join(diffs[:20]))
        shown = ", ".join(f"{k}={gucs[k]}" for k in SHOWN_SETTINGS if k in gucs)
        header = [f"planner settings match the source ({len(gucs)} settings, collation {expected.get('@datcollate')}): {shown}"]
        if "@rolesettings" not in expected:
            header.append("WARNING: role-level settings of the source were not recorded; rebuild the dataset (dump step) to record and compare them")
        roles = [f"{k[len('@role:'):]}={v}" for k, v in expected.items() if k.startswith("@role:")]
        if roles:
            header.append("WARNING: the source sets these for a role, which this tool's session does not run as: " + ", ".join(roles))
        return header

    def _prepare(self, old: dict, new: dict) -> list[str]:
        lines = [f"SET statement_timeout = {self.timeout_ms};"]
        for label, st in (("old", old), ("new", new)):
            types = ", ".join(t or "unknown" for t in st["types"])
            lines.append(f"PREPARE {label}_s{f'({types})' if st['params'] else ''} AS {st['sql']};")
        return lines

    def result_digests(self, old: dict, new: dict, old_setup: str, new_setup: str) -> dict:
        """Run each statement once in a rolled-back transaction: {label: (rows, md5 of sorted rows, md5 in output order)}."""
        lines = self._prepare(old, new)
        for label, st, setup in (("old", old, old_setup), ("new", new, new_setup)):
            args = ", ".join(literal(p) for p in st["params"])
            lines += [f"\\echo @@{label}", "BEGIN;", setup + (";" if setup else ""),
                      f"CREATE TEMP TABLE result_rows AS EXECUTE {label}_s{f'({args})' if st['params'] else ''};",
                      "SELECT count(*) || ' ' || coalesce(md5(string_agg(r::text, E'\\n' ORDER BY r::text)), '-') || ' '"
                      " || coalesce(md5(string_agg(r::text, E'\\n')), '-') FROM result_rows r;",
                      "ROLLBACK;"]
        try:
            out = self.psql("\n".join(lines) + "\n")
        except ToolError as e:
            raise ToolError(f"{e}\n(a statement that returns no rows cannot be compared; pass --no-result-check)") from e
        digests, label = {}, None
        for line in out.splitlines():
            m = re.match(r"^@@(old|new)$", line)
            if m:
                label = m.group(1)
            elif label and line.strip():
                n, srt, ordered = line.split()
                digests[label] = (int(n), srt, ordered)
        return digests

    def run(self, old: dict, new: dict, runs: int, mode: str, old_setup: str, new_setup: str) -> dict:
        """Run both statements interleaved; return {'old': [plan, ...], 'new': [plan, ...]}."""
        lines = [f"SET plan_cache_mode = force_{mode}_plan;"] + self._prepare(old, new)
        setups = {"old": old_setup, "new": new_setup}

        def explain(label: str, st: dict, marker: str) -> list[str]:
            args = ", ".join(literal(p) for p in st["params"])
            return [f"\\echo @@{label} {marker}", "BEGIN;", setups[label] + (";" if setups[label] else ""),
                    f"EXPLAIN (ANALYZE, BUFFERS, VERBOSE, FORMAT JSON) EXECUTE {label}_s{f'({args})' if st['params'] else ''};",
                    "ROLLBACK;"]

        stmts = {"old": old, "new": new}
        for label in ("old", "new"):
            lines += explain(label, stmts[label], "warmup")
        for i in range(runs):
            for label in (("old", "new") if i % 2 == 0 else ("new", "old")):
                lines += explain(label, stmts[label], str(i))
        return parse_runs(self.psql("\n".join(lines) + "\n"))


def parse_runs(output: str) -> dict:
    result: dict[str, list] = {"old": [], "new": []}
    label = marker = None
    buf: list[str] = []

    def flush() -> None:
        if label and marker != "warmup" and buf:
            result[label].append(json.loads("\n".join(buf))[0])

    for line in output.splitlines():
        m = re.match(r"^@@(old|new) (\S+)$", line)
        if m:
            flush()
            label, marker, buf = m.group(1), m.group(2), []
        else:
            buf.append(line)
    flush()
    return result




def walk(node: dict):
    yield node
    for child in node.get("Plans", []):
        yield from walk(child)


def normalise_index(name: str) -> str:
    return CHUNK_INDEX_RE.sub("", name)


def block_total(plan_run: dict, kinds: tuple[str, ...]) -> int:
    """Blocks of the root node plus unreferenced data-modifying CTEs, which run after the root and are not in its total."""
    root = plan_run["Plan"]
    nodes = list(walk(root))
    total = sum(root.get(k, 0) for k in kinds)
    referenced = {n[CTE_NAME] for n in nodes if CTE_NAME in n}
    for n in nodes:
        sub = n.get("Subplan Name", "")
        if (n.get("Parent Relationship") == "InitPlan" and sub.startswith("CTE ") and n[NODE_TYPE] in WRITERS
                and sub[4:] not in referenced):
            total += sum(n.get(k, 0) for k in kinds)
    return total


SHARED = (SHARED_HIT_BLOCKS, "Shared Read Blocks")
TEMP = ("Temp Read Blocks", "Temp Written Blocks")


def describe(runs: list[dict], catalog: dict) -> dict:
    """Plan shape from the last run and the measured series from all of them."""
    plan = runs[-1]["Plan"]
    nodes = list(walk(plan))
    hypertables = catalog["hypertables"]
    rows = catalog["rows"]

    def relation(node: dict) -> str:
        return f"{node.get('Schema', 'public')}.{node['Relation Name']}"

    def label(node: dict) -> str:
        rel = node[RELATION_NAME]
        m = CHUNK_RE.match(rel)
        return f"{hypertables.get(m.group(1), rel)} [{rel}]" if m else relation(node)

    def labelled(n: dict) -> str:
        t = n[NODE_TYPE]
        return f"{t} ({n['Custom Plan Provider']})" if "Custom Plan Provider" in n else t

    touched, planned = set(), set()
    for n in nodes:
        rel = n.get(RELATION_NAME)
        if rel and CHUNK_RE.match(rel):
            planned.add(rel)
            if n.get(ACTUAL_LOOPS, 1) > 0:
                touched.add(rel)
    seq = {relation(n): (label(n), rows.get(relation(n), 0)) for n in nodes
           if n[NODE_TYPE] == SEQ_SCAN and RELATION_NAME in n and n.get(ACTUAL_LOOPS, 1) > 0}
    at_start = sum(n.get("Chunks excluded during startup", 0) + n.get("Subplans Removed", 0) for n in nodes)
    at_run = sum(n.get("Chunks excluded during runtime", 0) for n in nodes)
    exec_ms = [r["Execution Time"] for r in runs]
    plan_ms = [r["Planning Time"] for r in runs]

    return {
        "node_types": Counter(labelled(n) for n in nodes),
        "indexes": sorted({normalise_index(n["Index Name"]) for n in nodes if "Index Name" in n}),
        "seq_scans": sorted(label for label, _ in seq.values()),
        "seq_relations": {rel: rows_ for rel, (_, rows_) in seq.items()},
        "seq_labels": {rel: lab for rel, (lab, _) in seq.items()},
        "chunks_planned": len(planned),
        "chunks_touched": len(touched),
        "excluded_at_start": at_start,
        "excluded_at_run": at_run,
        "actual_rows": plan.get("Actual Rows"),
        "exec_ms": exec_ms,
        "plan_ms": plan_ms,
        "total_ms": [e + p for e, p in zip(exec_ms, plan_ms)],
        "hit": [r["Plan"].get(SHARED_HIT_BLOCKS, 0) for r in runs],
        "read": [r["Plan"].get("Shared Read Blocks", 0) for r in runs],
        "buffers": [block_total(r, SHARED) for r in runs],
        "temp": [block_total(r, TEMP) for r in runs],
    }




def quantile(values: list[float], q: float) -> float:
    ordered = sorted(values)
    if len(ordered) == 1:
        return ordered[0]
    pos = q * (len(ordered) - 1)
    lo, hi = math.floor(pos), math.ceil(pos)
    return ordered[lo] + (ordered[hi] - ordered[lo]) * (pos - lo)


def p95(values: list[float]) -> float:
    ordered = sorted(values)
    return ordered[max(0, math.ceil(0.95 * len(ordered)) - 1)]


def iqr(values: list[float]) -> float:
    return quantile(values, 0.75) - quantile(values, 0.25)


def mann_whitney_p_greater(new: list[float], old: list[float]) -> float:
    """One-sided p that `new` is stochastically greater than `old` (normal approximation, tie-corrected)."""
    n1, n2 = len(new), len(old)
    pooled = sorted(new + old)
    ranks: dict[float, float] = {}
    i = 0
    while i < len(pooled):
        j = i
        while j + 1 < len(pooled) and pooled[j + 1] == pooled[i]:
            j += 1
        ranks[pooled[i]] = (i + j) / 2 + 1
        i = j + 1
    u1 = sum(ranks[v] for v in new) - n1 * (n1 + 1) / 2
    ties = Counter(pooled)
    n = n1 + n2
    tie_term = sum(t**3 - t for t in ties.values()) / (n * (n - 1))
    sigma = math.sqrt(n1 * n2 / 12 * ((n + 1) - tie_term))
    if sigma == 0:
        return 1.0
    z = (u1 - n1 * n2 / 2 - 0.5) / sigma
    return 0.5 * math.erfc(z / math.sqrt(2))


def slower(old_ms: list[float], new_ms: list[float], alpha: float = 0.01) -> str | None:
    """Why `new` is slower than `old` beyond the noise of the runs themselves, or None."""
    delta = statistics.median(new_ms) - statistics.median(old_ms)
    noise = max(iqr(old_ms), iqr(new_ms))
    p = mann_whitney_p_greater(new_ms, old_ms)
    if delta > noise and p < alpha:
        return f"+{delta:.3f} ms beyond noise {noise:.3f} ms (Mann-Whitney p={p:.4f})"
    return None


def judge(old: dict, new: dict, large_rows: int, mode: str = "generic") -> list[str]:
    """Regression flags for one mode. Noise comes from the runs: the larger inter-quartile range.

    In custom mode the plan is built on every execution, so planning counts with execution; a generic plan is built once.
    """
    flags = []
    new_seq = [r for r, rows in new["seq_relations"].items() if rows >= large_rows and r not in old["seq_relations"]]
    if new_seq:
        flags.append("new Seq Scan on large relation: "
                     + ", ".join(f"{new['seq_labels'][r]} (~{int(new['seq_relations'][r])} rows)" for r in new_seq))
    if new["chunks_touched"] > old["chunks_touched"]:
        flags.append(f"more chunks touched: {old['chunks_touched']} -> {new['chunks_touched']}")
    if statistics.median(new["buffers"]) > max(old["buffers"]):
        flags.append(f"more buffers: median {statistics.median(old['buffers']):g} -> {statistics.median(new['buffers']):g}"
                     f" (above every old run, max {max(old['buffers']):g})")
    if statistics.median(new["temp"]) > max(old["temp"]):
        flags.append(f"more temp blocks (sort or hash spill): median {statistics.median(old['temp']):g} -> {statistics.median(new['temp']):g}")
    key, what = ("total_ms", "slower per execution (planning + execution)") if mode == "custom" else ("exec_ms", "slower median")
    why = slower(old[key], new[key])
    if why:
        flags.append(f"{what}: {why}")
    return flags




def fmt_ms(v: float) -> str:
    return f"{v:.3f}"


def side_by_side(rows: list[tuple[str, str, str]], width: int = 38) -> str:
    """Two columns where both values are short, otherwise the old and new value on lines of their own."""
    w0 = max(len(r[0]) for r in rows)
    out = []
    for label, a, b in rows:
        if max(len(a), len(b)) <= width:
            out.append(f"  {label:<{w0}}  old: {a:<{width}}  new: {b}")
        else:
            out += [f"  {label:<{w0}}  old: {a}", f"  {'':<{w0}}  new: {b}"]
    return "\n".join(out)


def nodes_text(c: Counter) -> str:
    return ", ".join(f"{t} x{n}" if n > 1 else t for t, n in sorted(c.items()))


def report_mode(title: str, old: dict, new: dict, flags: list[str]) -> str:
    def stat(d: dict, key: str) -> str:
        v = d[key]
        return f"median {fmt_ms(statistics.median(v))}  p95 {fmt_ms(p95(v))}  noise(IQR) {fmt_ms(iqr(v))}  min {fmt_ms(min(v))}"

    def excluded(d: dict) -> str:
        return f"(excluded at start: {d['excluded_at_start']}, at runtime: {d['excluded_at_run']})"

    rows = [
        ("plan nodes", nodes_text(old["node_types"]), nodes_text(new["node_types"])),
        ("indexes used", ", ".join(old["indexes"]) or "-", ", ".join(new["indexes"]) or "-"),
        ("seq scans", ", ".join(old["seq_scans"]) or "-", ", ".join(new["seq_scans"]) or "-"),
        ("chunks touched/planned", f"{old['chunks_touched']}/{old['chunks_planned']} {excluded(old)}",
         f"{new['chunks_touched']}/{new['chunks_planned']} {excluded(new)}"),
        ("shared hit+read buffers", f"median {statistics.median(old['buffers']):g} (read {statistics.median(old['read']):g})",
         f"median {statistics.median(new['buffers']):g} (read {statistics.median(new['read']):g})"),
        ("temp blocks (median)", f"{statistics.median(old['temp']):g}", f"{statistics.median(new['temp']):g}"),
        ("execution ms", stat(old, "exec_ms"), stat(new, "exec_ms")),
        ("planning ms", stat(old, "plan_ms"), stat(new, "plan_ms")),
        ("rows returned", f"{old['actual_rows']:g}", f"{new['actual_rows']:g}"),
    ]
    out = [f"[{title}, {len(old['exec_ms'])} runs]", side_by_side(rows)]
    out += [f"  REGRESSION: {f}" for f in flags] or ["  no regression flagged"]
    return "\n".join(out)


def parameter_sets(st: dict, sets: list[list] | None) -> list[list]:
    return sets or [st["params"]]


def check_equivalent(db: Database, old: dict, new: dict, old_setup: str, new_setup: str) -> list[str]:
    """Both statements must return the same rows; a different result is no comparison at all."""
    digests = db.result_digests(old, new, old_setup, new_setup)
    if digests["old"][:2] != digests["new"][:2]:
        detail = "same count but different values" if digests["old"][0] == digests["new"][0] else "different row counts"
        raise ToolError(f"the statements do not return the same rows ({detail}: old {digests['old'][0]}, new {digests['new'][0]}); no verdict")
    if digests["old"][2] != digests["new"][2]:
        return ["the same rows come back in a different order"]
    return []


def compare(db: Database, old: dict, new: dict, runs: int, modes: tuple[str, ...], large_rows: int,
            old_setup: str, new_setup: str, old_sets: list[list] | None = None, new_sets: list[list] | None = None,
            check_results: bool = True) -> tuple[str, dict, dict]:
    old_sets, new_sets = parameter_sets(old, old_sets), parameter_sets(new, new_sets)
    if len(old_sets) != len(new_sets):
        raise ToolError("the old and new statements need the same number of parameter sets")
    catalog = db.catalog()
    notes = [f"parameter ${i} of the {name} statement has no type and is inferred from context; pass --{name}-types to match the driver"
             for name, st in (("old", old), ("new", new)) for i, t in enumerate(st["types"], 1) if t is None]
    text, verdict, raw = [], {}, {}
    for n, (o_params, n_params) in enumerate(zip(old_sets, new_sets), 1):
        o_st, n_st = {**old, "params": o_params}, {**new, "params": n_params}
        suffix = f", parameter set {n}/{len(old_sets)}" if len(old_sets) > 1 else ""
        warnings = check_equivalent(db, o_st, n_st, old_setup, new_setup) if check_results else []
        for mode in modes:
            measured = db.run(o_st, n_st, runs, mode, old_setup, new_setup)
            d_old, d_new = describe(measured["old"], catalog), describe(measured["new"], catalog)
            flags = judge(d_old, d_new, large_rows, mode)
            key = f"{mode}#{n}" if len(old_sets) > 1 else mode
            text.append(report_mode(f"{mode} plan{suffix}", d_old, d_new, flags) + "".join(f"\n  WARNING: {w}" for w in warnings))
            verdict[key] = {"flags": flags, "warnings": warnings, "old": summary(d_old), "new": summary(d_new)}
            raw[key] = (d_old, d_new)
    head = ["\n".join(f"WARNING: {w}" for w in notes)] if notes else []
    return "\n\n".join(head + text), verdict, raw


def summary(d: dict) -> dict:
    return {"nodes": dict(d["node_types"]), "indexes": d["indexes"], "seq_scans": d["seq_scans"],
            "chunks_touched": d["chunks_touched"], "buffers_median": statistics.median(d["buffers"]),
            "exec_ms_median": statistics.median(d["exec_ms"]), "exec_ms_p95": p95(d["exec_ms"]),
            "plan_ms_median": statistics.median(d["plan_ms"])}



DEVICE_SQL = ('select max("RecordedAtUtc") from telemetry.device_telemetry '
              'where logical_device_id = $1 and "MetricName" = $2')
DEVICE_DROP = ("do $$ declare i regclass; begin for i in select indexrelid::regclass from pg_index "
               "where indrelid = 'telemetry.device_telemetry'::regclass and not indisprimary "
               "loop execute 'drop index ' || i; end loop; end $$; "
               'alter table telemetry.device_telemetry drop constraint "PK_device_telemetry"')
WINDOW_SQL = ('select count(*) from telemetry.device_telemetry '
              'where logical_device_id = $1 and "MetricName" = $2 and "RecordedAtUtc" >= $3')
NO_INDEXES = "set local enable_indexscan = off; set local enable_indexonlyscan = off; set local enable_bitmapscan = off"
PLAN_HEAVY = (" where not exists (select 1 from pg_class c1"
              + "".join(f" join pg_class c{i} on c{i}.oid = c{i - 1}.oid" for i in range(2, 11)) + " where c1.oid = 1259 limit 0)")


def stmt(sql: str, params: list, types: list) -> dict:
    return {"sql": sql, "params": params, "types": types}


def future_chunk_setup(db: Database) -> str:
    """Insert one far-future row into the rolled-back transaction: a new, tiny, unanalysed chunk the planner seq-scans."""
    cols = db.psql("""select string_agg(case when column_name = 'Id' then 'gen_random_uuid()'
        when column_name = 'RecordedAtUtc' then quote_literal('2040-01-01') || '::timestamptz' else quote_ident(column_name) end,
        ', ' order by ordinal_position)
        from information_schema.columns where table_schema = 'telemetry' and table_name = 'device_telemetry'""").strip()
    return f"insert into telemetry.device_telemetry select {cols} from telemetry.device_telemetry limit 1"


def self_test(db: Database, runs: int, large_rows: int) -> int:
    """Inject each kind of slowdown inside rolled-back transactions and prove the tool flags it.

    A control with identical statements must stay clean, or the flags would be noise.
    """
    sample = db.psql("select logical_device_id, \"MetricName\", \"RecordedAtUtc\" - interval '1 day' "
                     "from telemetry.device_telemetry order by random() limit 1").strip().split("|")
    device, window = stmt(DEVICE_SQL, sample[:2], ["uuid", "text"]), stmt(WINDOW_SQL, sample, ["uuid", "text", "timestamptz"])
    heavy = {**window, "sql": f"select * from ({WINDOW_SQL}) q" + PLAN_HEAVY}
    top5 = stmt('select "Id" from telemetry.device_telemetry where logical_device_id = $1 and "MetricName" = $2 '
                'order by "RecordedAtUtc" desc limit 5', sample[:2], ["uuid", "text"])
    top4 = {**top5, "sql": top5["sql"].replace("limit 5", "limit 4")}
    future = future_chunk_setup(db)
    ok = True

    def report(name: str, good: bool, text: str = "") -> None:
        nonlocal ok
        print(f"self-test: {name}: {'ok' if good else 'FAILED'}")
        if not good:
            ok = False
            print(text)

    def flagged(verdict: dict) -> list[str]:
        return [f for v in verdict.values() for f in v["flags"]]

    text, verdict, _ = compare(db, device, device, runs, MODES, large_rows, "", "")
    report("control (identical statements)", not flagged(verdict), text)

    text, verdict, _ = compare(db, device, device, runs, MODES, large_rows, "", DEVICE_DROP)
    fl = flagged(verdict)
    report("detection of dropped indexes",
           any(f.startswith(NEW_SEQ_SCAN) for f in fl) and any(f.startswith("more buffers") for f in fl), text)

    nobody = ["00000000-0000-0000-0000-000000000000", sample[1]]
    only_future, recent = {**window, "params": nobody + ["2039-01-01"]}, {**window, "params": nobody + [sample[2]]}
    text, verdict, _ = compare(db, only_future, recent, runs, ("custom",), large_rows, future + "; " + NO_INDEXES, future + "; " + NO_INDEXES)
    report("seq scan on a large chunk behind a seq scan of an empty chunk",
           bool(verdict["custom"]["old"]["seq_scans"]) and any(f.startswith(NEW_SEQ_SCAN) for f in flagged(verdict)), text)

    text, verdict, raw = compare(db, window, heavy, runs, ("custom",), large_rows, "", "")
    d_old, d_new = raw["custom"]
    plan_delta = statistics.median(d_new["plan_ms"]) - statistics.median(d_old["plan_ms"])
    exec_delta = statistics.median(d_new["exec_ms"]) - statistics.median(d_old["exec_ms"])
    report("planning-time regression (planning dominates the slowdown)",
           any(f.startswith("slower per execution") for f in flagged(verdict)) and plan_delta > exec_delta, text)

    newest = db.psql("select max(\"RecordedAtUtc\") - interval '1 day' from telemetry.device_telemetry").strip()
    recent = {**window, "params": sample[:2] + [newest]}
    blind = {**recent, "sql": WINDOW_SQL.replace('"RecordedAtUtc" >= $3', "\"RecordedAtUtc\" + interval '0' >= $3")}
    text, verdict, _ = compare(db, recent, blind, runs, MODES, large_rows, "", "")
    report("chunk exclusion lost", all(any(f.startswith("more chunks touched") for f in v["flags"]) for v in verdict.values()), text)

    slow = {**recent, "sql": WINDOW_SQL + " and (select 1 from pg_sleep(0.02)) = 1"}
    text, verdict, _ = compare(db, recent, slow, runs, MODES, large_rows, "", "")
    report("slower execution", all(any(f.startswith("slower") for f in v["flags"]) for v in verdict.values()), text)

    try:
        compare(db, top5, top4, runs, ("custom",), large_rows, "", "")
        report("result mismatch is refused", False, "no error raised")
    except ToolError as e:
        report("result mismatch is refused", "do not return the same rows" in str(e), str(e))
    print("self-test: " + ("passed" if ok else "FAILED"))
    return 0 if ok else 1


def synthetic_run(root: dict, exec_ms: float = 1.0, plan_ms: float = 0.1) -> dict:
    return {"Plan": root, "Execution Time": exec_ms, "Planning Time": plan_ms}


def unit_checks() -> None:
    """Statistics, parsing and plan analysis the verdict rests on, against hand-built values."""
    assert quantile([1, 2, 3, 4], 0.5) == 2.5 and iqr([1, 2, 3, 4, 5]) == 2 and p95(list(range(1, 101))) == 95
    assert mann_whitney_p_greater([10, 11, 12, 13, 14], [1, 2, 3, 4, 5]) < 0.01
    assert mann_whitney_p_greater([1, 2, 3, 4, 5], [10, 11, 12, 13, 14]) > 0.99
    assert 0.2 < mann_whitney_p_greater([2, 4, 6, 8, 10], [1, 3, 5, 7, 9]) < 0.7
    st = parse_statement("-- @p0='ab''c' (DbType = Guid)\n-- @p1=NULL\n\nSELECT 1 WHERE a = @p0 AND b = @p1;", None, None)
    assert st["sql"] == "SELECT 1 WHERE a = $1 AND b = $2" and st["params"] == ["ab'c", None] and st["types"][0] == "uuid"
    st = parse_statement("-- @e='Pressed' (Size = 64)\n-- @t='2026-10-01' (Nullable = true) (DbType = DateTime)\nSELECT @e, @t", None, None)
    assert st["params"] == ["Pressed", "2026-10-01"] and st["types"] == [None, "timestamptz"]
    try:
        parse_statement("-- @a='{ a, b }' (DbType = Object)\nSELECT @a", None, None)
        raise AssertionError("an array parameter must be refused")
    except ToolError:
        pass
    chunk = {NODE_TYPE: SEQ_SCAN, "Schema": "_timescaledb_internal", RELATION_NAME: "_hyper_1_9_chunk"}
    small = {NODE_TYPE: SEQ_SCAN, "Schema": "_timescaledb_internal", RELATION_NAME: "_hyper_1_1_chunk"}
    cat = {"hypertables": {"1": "telemetry.t"},
           "rows": {"_timescaledb_internal._hyper_1_9_chunk": 50000.0, "_timescaledb_internal._hyper_1_1_chunk": 0.0}}
    old = describe([synthetic_run({NODE_TYPE: "Append", "Plans": [small]})], cat)
    new = describe([synthetic_run({NODE_TYPE: "Append", "Plans": [small, chunk]})], cat)
    assert any(f.startswith(NEW_SEQ_SCAN) for f in judge(old, new, 10000)), "a small seq scan must not excuse a large one"
    assert not judge(new, new, 10000, "custom")
    unexecuted = {**chunk, ACTUAL_LOOPS: 0}
    skipped = describe([synthetic_run({NODE_TYPE: "Append", "Plans": [small, unexecuted]})], cat)
    assert "_timescaledb_internal._hyper_1_9_chunk" not in skipped["seq_relations"], "a seq scan that never ran counts for nothing"
    jitter = [1.0, 1.01, 0.99, 1.02, 1.0, 1.01, 0.99, 1.0, 1.01, 1.0]
    flat = describe([synthetic_run({NODE_TYPE: "Result"}, e, 0.1 + (e - 1) / 10) for e in jitter], cat)
    planning = describe([synthetic_run({NODE_TYPE: "Result"}, e, 3.0 + (e - 1) / 10) for e in jitter], cat)
    assert any(f.startswith("slower per execution") for f in judge(flat, planning, 10000, "custom")), "custom mode counts planning"
    assert not any(f.startswith("slower") for f in judge(flat, planning, 10000, "generic")), "a generic plan is built once"
    cte = {NODE_TYPE: "ModifyTable", "Parent Relationship": "InitPlan", "Subplan Name": "CTE w", SHARED_HIT_BLOCKS: 558}
    assert block_total(synthetic_run({NODE_TYPE: "Result", SHARED_HIT_BLOCKS: 3, "Plans": [cte]}), SHARED) == 561
    used = {NODE_TYPE: "CTE Scan", CTE_NAME: "w"}
    assert block_total(synthetic_run({NODE_TYPE: "Result", SHARED_HIT_BLOCKS: 600, "Plans": [cte, used]}), SHARED) == 600




def read_statement(path: str, params: list[str] | None, types: str | None) -> dict:
    with open(path, encoding="utf-8") as f:
        text = f.read()
    return parse_statement(text, json.loads(params[0]) if params else None, types.split(",") if types else None)


def json_sets(params: list[str] | None) -> list[list] | None:
    sets = [json.loads(p) for p in params or []]
    return sets if len(sets) > 1 else None


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0], formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--old", help="file with the old statement (command text as sent to the server, or EF ToQueryString)")
    ap.add_argument("--new", help="file with the new statement")
    ap.add_argument("--old-params", action="append",
                    help='JSON array of the old statement parameters, e.g. \'["x", 5, null]\'; repeat for several parameter sets')
    ap.add_argument("--new-params", action="append", help="parameter sets of the new statement (default: the old ones)")
    ap.add_argument("--no-result-check", action="store_true", help="skip the same-rows check (a statement that returns no rows)")
    ap.add_argument("--settings", default=DEFAULT_SETTINGS, help="planner settings of the source database recorded by build-dataset.sh")
    ap.add_argument("--old-types", help="comma-separated parameter types when inference fails, e.g. uuid,timestamptz")
    ap.add_argument("--new-types", help="parameter types of the new statement (default: the old ones)")
    ap.add_argument("--old-setup", default="", help="SQL run inside each old run's transaction before the statement")
    ap.add_argument("--new-setup", default="", help="SQL run inside each new run's transaction before the statement")
    ap.add_argument("--runs", type=int, default=21, help="measured runs per statement and mode (default 21)")
    ap.add_argument("--modes", default=",".join(MODES), help="plan_cache_mode variants: custom,generic")
    ap.add_argument("--large-rows", type=int, default=10000, help="a Seq Scan is flagged on tables of at least this many rows")
    ap.add_argument("--container", default="reeve-plan-db")
    ap.add_argument("--dbname", default="reeve")
    ap.add_argument("--timeout-ms", type=int, default=120000)
    ap.add_argument("--json", action="store_true", help="print the verdict as JSON instead of the table")
    ap.add_argument("--self-test", action="store_true", help="inject slowdowns and prove the tool flags each one")
    args = ap.parse_args()

    try:
        unit_checks()
        db = Database(args.container, args.dbname, args.timeout_ms)
        header = db.environment(args.settings)
        if args.self_test:
            print("\n".join(header))
            return self_test(db, args.runs, args.large_rows)
        if not (args.old and args.new):
            ap.error("--old and --new are required")
        if args.runs < 5:
            ap.error("--runs must be at least 5: the noise is measured from the runs")
        new_params = args.new_params or args.old_params
        old = read_statement(args.old, args.old_params, args.old_types)
        new = read_statement(args.new, new_params, args.new_types or args.old_types)
        modes = tuple(m for m in args.modes.split(",") if m)
        text, verdict, _ = compare(db, old, new, args.runs, modes, args.large_rows, args.old_setup, args.new_setup,
                                   json_sets(args.old_params), json_sets(new_params), not args.no_result_check)
        print(json.dumps({"environment": header, "verdict": verdict}, indent=2) if args.json else "\n".join(header) + "\n\n" + text)
        return 1 if any(v["flags"] for v in verdict.values()) else 0
    except ToolError as e:
        print(f"sql-plan-compare: {e}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
