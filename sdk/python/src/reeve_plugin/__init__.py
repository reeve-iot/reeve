"""Reeve WASM plugin SDK (reeve:plugin@1.0.0)."""

__version__ = "1.0.0"
ABI_VERSION = "1.0.0"

from .errors import (  # noqa: E402,F401
    HostError, PermissionDenied, InvalidRequest, NotSupported, HostFailure,
    SdkError, is_permission_denied,
)
from .descriptor import (  # noqa: E402,F401
    PluginKind, PortDef, ConfigField, BlockDescriptor, PluginDescriptor, SCHEMA_VERSION,
)
from .http import HttpRequest, HttpResponse  # noqa: E402,F401
from .dispatch import bind_host_imports, call_host  # noqa: E402,F401
from . import host, capabilities, exports  # noqa: E402,F401
from .host import *  # noqa: E402,F401,F403
from .capabilities import *  # noqa: E402,F401,F403
