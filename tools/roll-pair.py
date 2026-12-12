#!/usr/bin/env python3
"""Pair selection for the host roll harness (docs/development/e2e-testing.md, "Host roll harness").

Prints key=value lines for the lane to source: the candidate build, the old release, the roll mode.
Mode none (nothing is admitted to roll from) exits 0 with a reason and starts no stack. Exit 0 on a valid pair, 1 on a refusal (both builds and the rule are named, no stack starts), 64 on
bad input. A pair is valid when core(old) < core(candidate), or the cores are equal and the old
build's commit is a strict ancestor of the candidate's.

Usage:
    tools/roll-pair.py [--candidate-ref REF] [--check-image]   # ROLL_TAG, ROLL_OLD_REF, ROLL_RUN_ID, BACKEND_IMAGE
    tools/roll-pair.py --self-test
"""

from __future__ import annotations

import argparse
import os
import re
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PROPS = "backend/Directory.Build.props"
TAG_1_0_0 = "v1.0.0"
TAG_1_1_0 = "v1.1.0"
TAG_1_2_0_RC_1 = "v1.2.0-rc.1"
TAG_1_1_1 = "v1.1.1"
TAG_1_2_0 = "v1.2.0"
RELEASE_TAG = re.compile(r"^v(\d+)\.(\d+)\.(\d+)$")
STAMP = re.compile(r"^(\d+)\.(\d+)\.(\d+)(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$")
PLAIN_CORE = re.compile(r"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$")


class Refusal(Exception):
    pass


class BadInput(Exception):
    pass


def git(repo: str, *args: str, check: bool = True) -> subprocess.CompletedProcess:
    result = subprocess.run(["git", "-C", repo, *args], capture_output=True, text=True)
    if check and result.returncode != 0:
        raise BadInput(f"git {' '.join(args)} failed: {result.stderr.strip()}")
    return result


def core_of(version: str) -> tuple[int, int, int]:
    match = STAMP.match(version)
    if not match:
        raise BadInput(f"'{version}' is not a SemVer version")
    return int(match.group(1)), int(match.group(2)), int(match.group(3))


def dotted(core: tuple[int, int, int]) -> str:
    return ".".join(str(part) for part in core)


def read_props(repo: str, commit: str) -> tuple[tuple[int, int, int], str]:
    text = git(repo, "show", f"{commit}:{PROPS}").stdout
    try:
        root = ET.fromstring(text)
    except ET.ParseError as exc:
        raise BadInput(f"{PROPS} does not parse: {exc}") from exc
    version = (root.findtext(".//Version") or "").strip()
    roll_from = (root.findtext(".//ReeveRollFrom") or "").strip()
    if not PLAIN_CORE.match(version):
        raise BadInput(f"{PROPS} Version '{version}' is not a plain X.Y.Z")
    if roll_from and not PLAIN_CORE.match(roll_from):
        raise BadInput(f"{PROPS} ReeveRollFrom '{roll_from}' is not a plain X.Y.Z")
    return core_of(version), roll_from


def releases(repo: str) -> dict[str, tuple[tuple[int, int, int], str]]:
    found = {}
    for tag in git(repo, "tag", "--list").stdout.split():
        match = RELEASE_TAG.match(tag)
        if match:
            commit = git(repo, "rev-list", "-n", "1", tag).stdout.strip()
            found[tag] = ((int(match.group(1)), int(match.group(2)), int(match.group(3))), commit)
    return found


def rule_failure(repo: str, tag: str, old_core, old_commit: str, cand_core, cand_commit: str, cand_name: str) -> str | None:
    rule = "core(old) < core(candidate), or equal cores with the old commit a strict ancestor of the candidate's"
    if old_core > cand_core:
        return f"{tag} (core {dotted(old_core)}) is above {cand_name} (core {dotted(cand_core)}); rule: {rule}"
    if old_core == cand_core:
        if old_commit == cand_commit:
            return f"{tag} and {cand_name} are the same commit; rule: {rule}"
        if git(repo, "merge-base", "--is-ancestor", old_commit, cand_commit, check=False).returncode != 0:
            return f"{tag} is not an ancestor of {cand_name} at an equal core ({dotted(cand_core)}); rule: {rule}"
    return None


def candidate_identity(tag_run: str, props_core: tuple[int, int, int], env: dict[str, str]) -> tuple[tuple[int, int, int], str]:
    if tag_run:
        if not tag_run.startswith("v"):
            raise BadInput(f"tag '{tag_run}' is not v<SemVer>")
        cand_stamp = tag_run[1:]
        return core_of(cand_stamp), cand_stamp
    return props_core, f"{dotted(props_core)}+roll.{env.get('ROLL_RUN_ID') or 'local'}"


def apply_roll_from_override(roll_from_override: str, tag_run: str, override: str, roll_from: str) -> str:
    if roll_from_override:
        if tag_run:
            raise Refusal("ROLL_FROM_OVERRIDE on a tag run would replace the roll-from the release stamps; unset it")
        if not override:
            raise Refusal("ROLL_FROM_OVERRIDE needs ROLL_OLD_REF: it exists to prove a named old release")
        if not PLAIN_CORE.match(roll_from_override):
            raise BadInput(f"ROLL_FROM_OVERRIDE '{roll_from_override}' is not a plain X.Y.Z")
        return ""
    return roll_from


def full_stop_pair(roll_from: str, override: str, known: dict, cand_commit: str, cand_core, cand_stamp: str) -> dict[str, str] | None:
    if roll_from and not override:
        named = f"v{roll_from}"
        if named not in known or known[named][1] == cand_commit:
            if core_of(roll_from) == cand_core:
                window = f"[{roll_from}, {roll_from}]"
                return {"mode": "none", "reason": f"full-stop window: no released build in {window} to roll from",
                        "candidate_stamp": cand_stamp, "candidate_core": dotted(cand_core), "candidate_commit": cand_commit}
    return None


def refuse_release_commit(known: dict, cand_commit: str, cand_core, cand_name: str) -> None:
    for tag, (core, commit) in known.items():
        if commit == cand_commit and core == cand_core:
            raise Refusal(f"{cand_name} is the commit of release {tag}: a release rolls beside nothing newer than itself")


def named_old_release(repo: str, wanted: str, known: dict, roll_from: str, roll_from_override: str, cand_core, cand_commit: str, cand_name: str) -> tuple[str, tuple[int, int, int], str]:
    if wanted not in known:
        raise Refusal(f"old release {wanted} is not a release tag (v<X.Y.Z>) in this checkout")
    old_tag = wanted
    old_core, old_commit = known[old_tag]
    failure = rule_failure(repo, old_tag, old_core, old_commit, cand_core, cand_commit, cand_name)
    if failure:
        raise Refusal(failure)
    if roll_from and old_core < core_of(roll_from):
        raise Refusal(f"{old_tag} is below ReeveRollFrom {roll_from}: the candidate refuses to start beside it")
    if roll_from_override and (core_of(roll_from_override) > old_core or core_of(roll_from_override) > cand_core):
        raise Refusal(f"ROLL_FROM_OVERRIDE {roll_from_override} must be at most the core of {old_tag} ({dotted(old_core)}) "
                      f"and of the candidate ({dotted(cand_core)}), or the candidate refuses {old_tag}")
    return old_tag, old_core, old_commit


def newest_valid_old_release(repo: str, known: dict, tag_run: str, cand_core, cand_commit: str, cand_name: str) -> tuple[str, tuple[int, int, int], str]:
    ordered = sorted(known, key=lambda tag: known[tag][0], reverse=True)
    old_tag = ""
    for tag in ordered:
        core, commit = known[tag]
        if tag_run and core >= cand_core:
            continue
        if rule_failure(repo, tag, core, commit, cand_core, cand_commit, cand_name) is None:
            old_tag = tag
            break
    if not old_tag:
        raise Refusal(f"no release is a valid old side for {cand_name}; rule: core(old) < core(candidate), "
                      "or equal cores with the old commit a strict ancestor of the candidate's")
    old_core, old_commit = known[old_tag]
    return old_tag, old_core, old_commit


def select(repo: str, candidate_ref: str, env: dict[str, str]) -> dict[str, str]:
    tag_run = env.get("ROLL_TAG", "")
    override = env.get("ROLL_OLD_REF", "")
    if tag_run and override:
        raise Refusal(f"ROLL_OLD_REF={override} on a tag run would replace the release the rule names; unset it")

    cand_commit = git(repo, "rev-parse", f"{candidate_ref}^{{commit}}").stdout.strip()
    props_core, roll_from = read_props(repo, cand_commit)
    cand_core, cand_stamp = candidate_identity(tag_run, props_core, env)
    cand_name = f"candidate {cand_stamp}"

    known = releases(repo)
    roll_from_override = env.get("ROLL_FROM_OVERRIDE", "")
    roll_from = apply_roll_from_override(roll_from_override, tag_run, override, roll_from)
    if roll_from and core_of(roll_from) > cand_core:
        raise Refusal(f"ReeveRollFrom {roll_from} is above the candidate's core {dotted(cand_core)}")

    full_stop = full_stop_pair(roll_from, override, known, cand_commit, cand_core, cand_stamp)
    if full_stop is not None:
        return full_stop

    if not tag_run:
        refuse_release_commit(known, cand_commit, cand_core, cand_name)

    wanted = override or (f"v{roll_from}" if roll_from else "")
    if wanted:
        old_tag, old_core, old_commit = named_old_release(repo, wanted, known, roll_from, roll_from_override, cand_core, cand_commit, cand_name)
    else:
        old_tag, old_core, old_commit = newest_valid_old_release(repo, known, tag_run, cand_core, cand_commit, cand_name)

    old_stamp = old_tag[1:]
    if old_stamp == cand_stamp:
        raise Refusal(f"{old_tag} and {cand_name} carry the same build stamp")
    return {
        "mode": "round-trip" if roll_from else "forward-only",
        "candidate_stamp": cand_stamp,
        "candidate_core": dotted(cand_core),
        "candidate_commit": cand_commit,
        "old_tag": old_tag,
        "old_version": old_stamp,
        "old_commit": old_commit,
        "roll_from_arg": roll_from or roll_from_override or dotted(old_core),
    }


def image_reference(base: str, pair: dict[str, str]) -> str:
    return f"{base}:{pair['old_version']}"


def image_exists(reference: str) -> bool:
    result = subprocess.run(["docker", "pull", "-q", reference], capture_output=True, text=True)
    if result.returncode != 0:
        print(result.stderr.strip(), file=sys.stderr)
    return result.returncode == 0


def run(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--repo", default=REPO_ROOT)
    parser.add_argument("--candidate-ref", default="HEAD")
    parser.add_argument("--check-image", action="store_true", help="refuse when BACKEND_IMAGE:<old version> could not be pulled")
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args(argv)
    if args.self_test:
        return self_test()
    try:
        pair = select(args.repo, args.candidate_ref, dict(os.environ))
        if args.check_image and pair["mode"] != "none":
            image = image_reference(os.environ["BACKEND_IMAGE"], pair)
            if not image_exists(image):
                raise Refusal(f"old build image {image} could not be pulled")
    except Refusal as exc:
        print(f"roll-pair: refused: {exc}", file=sys.stderr)
        return 1
    except (BadInput, KeyError) as exc:
        print(f"roll-pair: bad input: {exc}", file=sys.stderr)
        return 64
    for key, value in pair.items():
        print(f"{key}={value}")
    return 0



PROPS_TEMPLATE = (
    "<Project><PropertyGroup><!-- <Version> in a comment --><Version>{version}</Version>"
    "<ReeveRollFrom>{roll_from}</ReeveRollFrom></PropertyGroup></Project>\n"
)


def self_test_repo_helpers(repo: str):
    env = dict(os.environ, GIT_AUTHOR_NAME="t", GIT_AUTHOR_EMAIL="t@t", GIT_COMMITTER_NAME="t", GIT_COMMITTER_EMAIL="t@t")

    def sh(*args: str) -> str:
        result = subprocess.run(["git", "-C", repo, *args], capture_output=True, text=True, env=env)
        if result.returncode != 0:
            raise RuntimeError(f"git {args}: {result.stderr}")
        return result.stdout.strip()

    def commit(version: str, roll_from: str = "", note: str = "") -> str:
        with open(os.path.join(repo, PROPS), "w") as handle:
            handle.write(PROPS_TEMPLATE.format(version=version, roll_from=roll_from) + (f"<!-- {note} -->\n" if note else ""))
        sh("add", "-A")
        sh("commit", "-q", "-m", f"{version} {roll_from} {note}")
        return sh("rev-parse", "HEAD")

    return sh, commit


def build_self_test_repo(repo: str):
    os.makedirs(os.path.join(repo, "backend"))
    sh, commit = self_test_repo_helpers(repo)
    sh("init", "-q", "-b", "main")
    a0 = commit("1.0.0")
    sh("tag", TAG_1_0_0)
    commit("1.1.0")
    sh("tag", TAG_1_1_0)
    sh("tag", TAG_1_2_0_RC_1)
    sh("tag", "not-a-release")
    sh("tag", "v1.1.0-rc.1")
    sh("checkout", "-q", "-b", "side", a0)
    commit("1.1.1")
    sh("tag", TAG_1_1_1)
    sh("checkout", "-q", "main")
    b = commit("1.1.0", note="b")
    return sh, b


def select_for_self_test(repo: str, env_vars: dict[str, str]) -> tuple[dict[str, str], int]:
    try:
        return select(repo, "HEAD", env_vars), 0
    except Refusal:
        return {}, 1
    except BadInput:
        return {}, 64


def check_self_test_case(name: str, got: dict[str, str], code: int, want_code: int, want: dict[str, str] | None, failures: list[str]) -> None:
    if code != want_code:
        failures.append(f"{name}: exit {code}, wanted {want_code}")
    for key, value in (want or {}).items():
        if got.get(key) != value:
            failures.append(f"{name}: {key}={got.get(key)!r}, wanted {value!r}")
    if code == 0 and got["mode"] != "none":
        want_image = f"r/b:{got['old_tag'][1:]}"
        if image_reference("r/b", got) != want_image:
            failures.append(f"{name}: image reference is {image_reference('r/b', got)!r}, wanted {want_image!r}")


def run_self_test_cases(expect) -> None:
    expect("HEAD after v1.1.0 gives v1.1.0 forward-only", {"ROLL_RUN_ID": "7"}, "main", 0,
           {"old_tag": TAG_1_1_0, "mode": "forward-only", "roll_from_arg": "1.1.0", "candidate_stamp": "1.1.0+roll.7"})
    expect("HEAD equal to v1.1.0 is refused", {}, TAG_1_1_0, 1)
    expect("tag v1.1.0 gives v1.0.0", {"ROLL_TAG": TAG_1_1_0}, TAG_1_1_0, 0,
           {"old_tag": TAG_1_0_0, "mode": "forward-only", "candidate_stamp": "1.1.0", "roll_from_arg": "1.0.0"})
    expect("tag v1.2.0-rc.1 gives the newest release below its core", {"ROLL_TAG": TAG_1_2_0_RC_1}, TAG_1_2_0_RC_1, 0,
           {"old_tag": TAG_1_1_1, "candidate_stamp": "1.2.0-rc.1"})
    expect("a side-branch tag is never chosen at an equal core", {}, "main", 0, {"old_tag": TAG_1_1_0}, props=("1.1.1", ""))
    expect("RollFrom 1.0.0 gives v1.0.0 round-trip", {}, "main", 0,
           {"old_tag": TAG_1_0_0, "mode": "round-trip", "roll_from_arg": "1.0.0"}, props=("1.1.0", "1.0.0"))
    expect("RollFrom naming a missing tag is refused", {}, "main", 1, props=("1.1.0", "0.9.0"))
    expect("RollFrom above the candidate core is refused", {}, "main", 1, props=("1.1.0", "1.2.0"))
    expect("override on a tag run is refused", {"ROLL_TAG": TAG_1_2_0_RC_1, "ROLL_OLD_REF": TAG_1_0_0}, TAG_1_2_0_RC_1, 1)
    expect("override on a non-tag run picks the named release", {"ROLL_OLD_REF": TAG_1_0_0}, "main", 0, {"old_tag": TAG_1_0_0})
    expect("override naming the side-branch tag is refused", {"ROLL_OLD_REF": TAG_1_1_1}, "main", 1)
    expect("an old core above the candidate is refused", {"ROLL_OLD_REF": TAG_1_1_1}, "main", 1, props=("1.0.5", ""))
    expect("override below the roll-from is refused", {"ROLL_OLD_REF": TAG_1_0_0}, "main", 1, props=("1.1.0", "1.1.0"))
    expect("bad props version exits 64", {}, "main", 64, props=("eight", ""))
    expect("bad props roll-from exits 64", {}, "main", 64, props=("1.1.0", "01.0.0"))
    expect("a full-stop window admits nothing to roll from and is not an error", {"ROLL_RUN_ID": "9"}, "main", 0,
           {"mode": "none", "reason": "full-stop window: no released build in [1.2.0, 1.2.0] to roll from"}, props=("1.2.0", "1.2.0"))
    expect("the release tag of the full-stop window itself is the same state", {"ROLL_TAG": TAG_1_2_0}, "main", 0,
           {"mode": "none"}, props=("1.2.0", "1.2.0"), tags=((TAG_1_2_0, "HEAD"),))
    expect("RollFrom naming a released build gives round-trip from it", {}, "main", 0,
           {"old_tag": TAG_1_2_0, "mode": "round-trip", "roll_from_arg": "1.2.0"}, props=("1.3.0", "1.2.0"), tags=((TAG_1_2_0, "b"),))
    expect("a proof run names the old release and its own roll-from", {"ROLL_OLD_REF": TAG_1_1_0, "ROLL_FROM_OVERRIDE": "1.1.0"}, "main", 0,
           {"old_tag": TAG_1_1_0, "mode": "forward-only", "roll_from_arg": "1.1.0"}, props=("1.2.0", "1.2.0"))
    expect("a proof roll-from above the old release is refused", {"ROLL_OLD_REF": TAG_1_1_0, "ROLL_FROM_OVERRIDE": "1.2.0"}, "main", 1, props=("1.2.0", "1.2.0"))
    expect("a proof roll-from without an old ref is refused", {"ROLL_FROM_OVERRIDE": "1.1.0"}, "main", 1, props=("1.2.0", "1.2.0"))
    expect("a proof roll-from on a tag run is refused", {"ROLL_TAG": TAG_1_2_0_RC_1, "ROLL_OLD_REF": TAG_1_1_0, "ROLL_FROM_OVERRIDE": "1.1.0"}, TAG_1_2_0_RC_1, 1)
    expect("a malformed proof roll-from exits 64", {"ROLL_OLD_REF": TAG_1_1_0, "ROLL_FROM_OVERRIDE": "1.1"}, "main", 64)
    expect("no release below is refused", {"ROLL_TAG": TAG_1_0_0}, TAG_1_0_0, 1)


def self_test() -> int:
    failures: list[str] = []
    with tempfile.TemporaryDirectory() as scratch:
        repo = os.path.join(scratch, "repo")
        sh, b = build_self_test_repo(repo)

        def expect(name: str, env_vars: dict[str, str], ref: str, want_code: int, want: dict[str, str] | None = None, props: tuple[str, str] | None = None, tags: tuple[tuple[str, str], ...] = ()) -> None:
            sh("checkout", "-q", "-f", ref)
            if props is not None:
                with open(os.path.join(repo, PROPS), "w") as handle:
                    handle.write(PROPS_TEMPLATE.format(version=props[0], roll_from=props[1]))
                sh("add", "-A")
                sh("commit", "-q", "-m", "props variant")
            for tag_name, target in tags:
                sh("tag", tag_name, "HEAD" if target == "HEAD" else b)
            got, code = select_for_self_test(repo, env_vars)
            check_self_test_case(name, got, code, want_code, want, failures)
            for tag_name, _ in tags:
                sh("tag", "-d", tag_name)
            sh("checkout", "-q", "-f", "main")
            sh("reset", "-q", "--hard", b)

        run_self_test_cases(expect)

    for failure in failures:
        print(f"roll-pair self-test FAIL: {failure}", file=sys.stderr)
    print(f"roll-pair self-test: {'FAILED' if failures else 'passed'} ({len(failures)} failure(s))")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(run(sys.argv[1:]))
