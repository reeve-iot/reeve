"""HTTP request/response helpers for the http_fetch capability (base64 bodies)."""
from __future__ import annotations
import base64
from dataclasses import dataclass, field
from typing import Any, Dict, Optional


@dataclass
class HttpRequest:
    method: str
    url: str
    headers: Dict[str, str] = field(default_factory=dict)
    body: bytes = b""
    timeout_ms: Optional[int] = None

    @classmethod
    def get(cls, url: str, headers: Optional[Dict[str, str]] = None, timeout_ms: Optional[int] = None) -> "HttpRequest":
        return cls("GET", url, headers or {}, b"", timeout_ms)

    @classmethod
    def post(cls, url: str, body: bytes = b"", headers: Optional[Dict[str, str]] = None, timeout_ms: Optional[int] = None) -> "HttpRequest":
        return cls("POST", url, headers or {}, body, timeout_ms)

    def to_wire(self) -> Dict[str, Any]:
        wire: Dict[str, Any] = {"method": self.method, "url": self.url}
        if self.headers:
            wire["headers"] = self.headers
        if self.body:
            wire["bodyB64"] = base64.b64encode(self.body).decode("ascii")
        if self.timeout_ms is not None:
            wire["timeoutMs"] = self.timeout_ms
        return wire


@dataclass
class HttpResponse:
    status: int
    headers: Dict[str, str] = field(default_factory=dict)
    body: bytes = b""

    @classmethod
    def from_wire(cls, value: Dict[str, Any]) -> "HttpResponse":
        b64 = value.get("bodyB64") or ""
        return cls(
            int(value.get("status", 0)),
            dict(value.get("headers") or {}),
            base64.b64decode(b64) if b64 else b"",
        )

    def is_success(self) -> bool:
        """True for a 2xx status. Mirrors Rust ``HttpResponse::is_success``."""
        return 200 <= self.status < 300

    def text(self, encoding: str = "utf-8") -> str:
        return self.body.decode(encoding)
