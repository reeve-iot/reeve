"""Typed errors mapped from the host response envelope."""
from __future__ import annotations
from typing import Optional


class HostError(Exception):
    """Base for all host-call failures. `error` is the machine reason, `code` the
    permission code (when permission_denied), `message` the human text."""

    def __init__(self, message: str = "", *, error: Optional[str] = None, code: Optional[str] = None):
        super().__init__(message or error or "host error")
        self.error = error
        self.code = code
        self.message = message

    @property
    def permission_code(self) -> Optional[str]:
        return self.code


class PermissionDenied(HostError):
    """A gated capability was called without the required grant."""


class InvalidRequest(HostError):
    """The host rejected the request as malformed/invalid."""


class NotSupported(HostError):
    """The capability is recognised but unimplemented in this ABI version."""


class HostFailure(HostError):
    """The host capability threw an unexpected error (envelope error == host_error)."""


class SdkError(HostError):
    """A guest-side SDK error (encode/decode/binding) — not from the host."""


def is_permission_denied(err: BaseException) -> bool:
    return isinstance(err, PermissionDenied)


def map_error(error: Optional[str], code: Optional[str], message: Optional[str]) -> HostError:
    msg = message or ""
    if error == "permission_denied":
        return PermissionDenied(msg, error=error, code=code)
    if error == "invalid_request":
        return InvalidRequest(msg, error=error, code=code)
    if error == "host_error":
        return HostFailure(msg, error=error, code=code)
    if error == "not_supported":
        return NotSupported(msg, error=error, code=code)
    if error is None:
        return SdkError("envelope had ok:false but no error field")
    return HostError(msg, error=error, code=code)
