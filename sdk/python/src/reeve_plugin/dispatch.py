"""Bind the entry-file host-import stubs (named `__host_<op>`) into a registry,
and call them with envelope encode/decode.

extism-py only wires `@import_fn` stubs that are top-level defs in the author's
entry file. The scaffolder emits them as `__host_<op>`; the author calls
`reeve_plugin.bind_host_imports(globals())` once, then the typed wrappers in
host.py/capabilities.py reach the host through `call_host`.
"""
from __future__ import annotations
from typing import Any, Callable, Dict, Optional
from .envelope import encode_request, decode_response
from .errors import SdkError

_PREFIX = "__host_"
_REGISTRY: Dict[str, Callable] = {}


def bind_host_imports(entry_globals: Dict[str, Any]) -> None:
    """Capture every top-level `__host_<op>` callable from the entry file's globals."""
    for name, val in entry_globals.items():
        if name.startswith(_PREFIX) and callable(val):
            _REGISTRY[name[len(_PREFIX):]] = val


def raw(op: str) -> Optional[Callable]:
    return _REGISTRY.get(op)


def call_host(op: str, request: Any = None) -> Any:
    """Invoke a JSON-string-in/JSON-string-out host import and return its value."""
    fn = _REGISTRY.get(op)
    if fn is None:
        raise SdkError(
            f"host import '{op}' is not declared in the entry file; "
            f"regenerate it with `reeve-plugin scaffold <world>`"
        )
    return decode_response(fn(encode_request(request)))
