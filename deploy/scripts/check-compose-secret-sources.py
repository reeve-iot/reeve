#!/usr/bin/env python3

import json
import sys


SECRET_SETTINGS = (
    "Database__Password", "Redis__Password", "Authentication__Jwt__SigningKey",
    "Authentication__Oidc__StateSigningKey",
    "BootstrapAdmin__InitialPassword", "Metrics__BearerToken", "Plugins__GitHubToken",
    "MatterBridge__WorkloadToken", "REEVE_POOL_TOKEN", "Plugins__Pools__Default__Token",
    "Cameras__MediaPlane__Password", "Cameras__MediaPlane__IngestSecret",
    "DataProtection__Kek", "DataProtection__KekPrevious",
    "Cluster__Redis__AskAuthenticationKey", "Cluster__Redis__AskAuthenticationPreviousKey", "REEVE_WORKLOAD_TOKEN", "MATTER_DAC_KEY",
)


def environment_pairs(service):
    environment = service.get("environment") or {}
    if isinstance(environment, list):
        pairs = {}
        for item in environment:
            if "=" in item:
                key, value = item.split("=", 1)
                pairs[key] = value
        environment = pairs
    return environment


def matching_setting(normalized):
    return next((candidate for candidate in SECRET_SETTINGS
                 if normalized in (candidate.casefold(), candidate.casefold() + "_file",
                                   candidate.casefold() + "_ref")), None)


def configured_sources(environment):
    sources = {}
    for key, value in environment.items():
        normalized = key.casefold()
        setting = matching_setting(normalized)
        if setting is None:
            continue
        form = ("value" if normalized == setting.casefold()
                else "file" if normalized.endswith("_file") else "ref")
        if value is not None and (form == "file" or str(value).strip()):
            sources.setdefault(setting, (setting, []))[1].append(form)
    return sources


def conflicts(config):
    for service_name, service in sorted(config.get("services", {}).items()):
        sources = configured_sources(environment_pairs(service))
        for setting, forms in sources.values():
            if len(forms) > 1:
                yield f"{service_name}: {setting} has multiple sources ({', '.join(forms)})"


def self_test():
    cases = (
        ({"Database__Password_FILE": "", "Database__Password_REF": "bao:db#password"},
         ["backend: Database__Password has multiple sources (file, ref)"]),
        ({"Database__Password_FILE": "/run/secrets/db", "Database__Password_REF": "bao:db#password"},
         ["backend: Database__Password has multiple sources (file, ref)"]),
        ({"Database__Password": "", "Database__Password_REF": ""}, []),
        ({"Database__Password": "", "Database__Password_FILE": "/run/secrets/db"}, []),
        ({"Database__Password": "", "Database__Password_FILE": None}, []),
        ({"Plugins__Pools__Default__Token": "rpt_x", "Plugins__Pools__Default__Token_FILE": "/run/secrets/t"},
         ["backend: Plugins__Pools__Default__Token has multiple sources (value, file)"]),
        ({"Plugins__Pools__Default__Token_FILE": "/run/secrets/t"}, []),
    )
    for environment, expected in cases:
        errors = list(conflicts({"services": {"backend": {"environment": environment}}}))
        if errors != expected:
            raise SystemExit(f"self-test failed for {environment!r}: {errors!r}")
    print("Compose secret-source checker self-test passed.")


if __name__ == "__main__":
    if sys.argv[1:] == ["--self-test"]:
        self_test()
    elif sys.argv[1:]:
        raise SystemExit("usage: check-compose-secret-sources.py [--self-test]")
    else:
        errors = list(conflicts(json.load(sys.stdin)))
        if errors:
            print("Conflicting secret sources in rendered Compose config:", file=sys.stderr)
            print("\n".join(errors), file=sys.stderr)
            raise SystemExit(1)
