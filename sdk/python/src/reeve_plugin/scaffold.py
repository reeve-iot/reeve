"""Codegen for the author's entry ``plugin.py``.

extism-py scans ONLY the entry file's top-level defs for ``@extism.import_fn``
host stubs and ``@extism.plugin_fn`` exports — it does NOT follow imports.
Therefore, those decorated defs MUST be top-level in the author's entry file;
they cannot live in the ``reeve_plugin`` library.

This module renders a complete entry file per world in a fixed, deterministic
order:
  1. ``@import_fn`` host-stub definitions
  2. ``reeve.bind_host_imports(globals())``
  3. ``@plugin_fn`` export definitions (one-liners delegating to reeve.exports)
  4. Callback skeletons the author fills in

The library (``reeve_plugin``) provides all the logic; the generated entry file
is the thin glue that extism-py's single-file decorator scan requires.
"""
from __future__ import annotations
from typing import Dict, List, Tuple


_BASELINE: List[str] = [
    "secret_protect",
    "secret_unprotect",
    "audit_write",
    "issue_raise",
    "issue_clear",
    "device_emit_discovered",
    "device_emit_state",
    "device_emit_availability",
    "device_emit_removed",
]

_GATED: List[str] = [
    "http_fetch",
    "devices_list",
    "devices_get",
    "devices_control",
    "device_meta_get",
    "device_meta_set",
    "device_meta_delete",
    "scenes_list",
    "scenes_activate",
    "settings_get",
    "settings_set",
    "storage_get",
    "storage_put",
    "storage_delete",
    "storage_exists",
    "cache_get",
    "cache_set",
    "cache_remove",
    "cache_get_delete",
    "mqtt_publish",
    "plugins_get_peers",
    "plugins_invoke",
    "users_push_list",
    "users_push_delete",
    "oauth_client_get_token",
]


_WORLDS: Dict[str, Tuple[bool, List[str]]] = {
    "workflow-block":    (False, ["describe", "execute"]),
    "notification-sink": (True,  ["describe", "send", "test", "handle_peer_call"]),
    "http-endpoint":     (True,  ["describe", "handle_request", "handle_peer_call"]),
    "trigger":           (True,  ["describe", "on_event"]),
    "mqtt-subscriber":   (True,  ["describe", "on_event", "handle_peer_call"]),
    "device-driver":     (True,  ["describe", "on_event", "execute", "handle_peer_call"]),
}


_EXPORT_BODY: Dict[str, str] = {
    "describe":        "    reeve.exports.handle_describe(_describe)",
    "execute":         "    reeve.exports.handle_execute(_execute)",
    "send":            "    reeve.exports.handle_send(_send)",
    "test":            "    reeve.exports.handle_test(_test)",
    "handle_request":  "    reeve.exports.handle_request(_handle_request)",
    "on_event":        "    reeve.exports.handle_event(_on_event)",
    "handle_peer_call":"    reeve.exports.handle_peer_call(_handle_peer_call)",
}

_EXPORT_BODY_BY_WORLD: Dict[str, Dict[str, str]] = {
    "device-driver": {
        "execute": "    reeve.exports.handle_command(_execute)",
    },
}


def _export_body(world: str, name: str) -> str:
    """The one-liner delegating body for `name`, honouring per-world overrides."""
    return _EXPORT_BODY_BY_WORLD.get(world, {}).get(name, _EXPORT_BODY[name])



def _import_stub(op: str) -> str:
    """Return the two-line ``@import_fn`` stub for one host op."""
    if op == "log":
        return (
            '@extism.import_fn("extism:host/user", "log")\n'
            "def __host_log(level: int, message: str): ...\n"
        )
    return (
        f'@extism.import_fn("extism:host/user", "{op}")\n'
        f"def __host_{op}(req: str) -> str: ...\n"
    )


def _callback_skeletons(world: str, export_names: List[str]) -> str:
    """Generate author-editable callback skeletons for every export in the world."""
    parts: List[str] = []

    if "describe" in export_names:
        if world == "workflow-block":
            parts.append(
                "def _describe():\n"
                "    return reeve.PluginDescriptor.block(\n"
                '        "My Block Plugin",\n'
                "        [\n"
                "            reeve.BlockDescriptor(\n"
                '                block_type_id="my.block",\n'
                '                display_name="My Block",\n'
                "                inputs=[reeve.PortDef.required("
                '"name", "Name", "String")],\n'
                "                outputs=[reeve.PortDef.required("
                '"result", "Result", "String")],\n'
                "                is_idempotent=True,\n"
                "            )\n"
                "        ],\n"
                "    )\n"
            )
        else:
            kind = world.replace("-", "_")
            display = " ".join(w.capitalize() for w in world.split("-"))
            parts.append(
                "def _describe():\n"
                f'    return reeve.PluginDescriptor.{kind}("My {display}")\n'
            )

    if "execute" in export_names:
        if world == "device-driver":
            parts.append(
                "def _execute(command_json):\n"
                "    # TODO: parse command_json and translate each canonical value to vendor wire form\n"
                '    return "{}"\n'
            )
        else:
            parts.append(
                "def _execute(block_type_id, inputs):\n"
                "    # TODO: dispatch on block_type_id; return a dict of output-port -> value\n"
                "    return {\"result\": inputs.get(\"name\", \"\")}\n"
            )

    if "send" in export_names:
        parts.append(
            "def _send(input_str):\n"
            "    # TODO: deliver the notification\n"
            "    pass\n"
        )

    if "test" in export_names:
        parts.append(
            "def _test(input_str):\n"
            "    # TODO: verify connectivity; return a list of {success: bool, ...}\n"
            '    return [{"success": True}]\n'
        )

    if "handle_request" in export_names:
        parts.append(
            "def _handle_request(request_json):\n"
            "    # TODO: handle HTTP request; return JSON response string\n"
            '    return "{}"\n'
        )

    if "on_event" in export_names:
        parts.append(
            "def _on_event(event_json):\n"
            "    # TODO: process the event\n"
            '    return ""\n'
        )

    if "handle_peer_call" in export_names:
        parts.append(
            "def _handle_peer_call(caller_type_id, caller_instance_id, payload):\n"
            "    # TODO: handle peer RPC call; return reply string\n"
            '    return ""\n'
        )

    return "\n".join(parts)



def render(world: str) -> str:
    """Render a complete entry ``plugin.py`` for the given world.

    Parameters
    ----------
    world:
        One of the six supported world names (e.g. ``"notification-sink"``).

    Returns
    -------
    str
        The full Python source of the scaffolded entry file.

    Raises
    ------
    ValueError
        If *world* is not one of the six supported worlds.
    """
    if world not in _WORLDS:
        raise ValueError(
            f"unknown world {world!r}; must be one of {sorted(_WORLDS)}"
        )

    has_gated, export_names = _WORLDS[world]

    ops: List[str] = ["log"] + list(_BASELINE)
    if has_gated:
        ops += list(_GATED)

    stubs = "\n".join(_import_stub(op) for op in ops)

    export_defs = "\n\n".join(
        f"@extism.plugin_fn\ndef {name}():\n{_export_body(world, name)}"
        for name in export_names
    )

    callbacks = _callback_skeletons(world, export_names)

    return (
        f'"""Reeve {world} plugin (reeve:plugin@1.0.0).\n\n'
        f"Generated by ``reeve-plugin scaffold {world}``.  The block marked\n"
        "GENERATED wires the host imports + exports that extism-py must see in\n"
        "this file — do not edit it.  Put your logic in the _callbacks below\n"
        "(or import it from your own modules).\n"
        '"""\n'
        "import extism\n"
        "import reeve_plugin as reeve\n"
        "\n"
        "# ============================= GENERATED — do not edit =============================\n"
        f"{stubs}\n"
        "reeve.bind_host_imports(globals())\n"
        "\n"
        f"{export_defs}\n"
        "# ========================== end GENERATED ==========================\n"
        "\n"
        f"{callbacks}"
    )
