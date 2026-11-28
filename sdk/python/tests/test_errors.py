import sys, pathlib
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "src"))

from reeve_plugin.errors import (
    map_error, PermissionDenied, InvalidRequest, NotSupported, HostFailure,
    SdkError, is_permission_denied,
)


def test_permission_denied_carries_code():
    e = map_error("permission_denied", "cache", "no grant")
    assert isinstance(e, PermissionDenied)
    assert is_permission_denied(e)
    assert e.permission_code == "cache"
    assert "no grant" in str(e)


def test_each_reason_maps_to_its_type():
    assert isinstance(map_error("invalid_request", None, "bad"), InvalidRequest)
    assert isinstance(map_error("host_error", None, "boom"), HostFailure)
    assert isinstance(map_error("not_supported", None, "nope"), NotSupported)


def test_missing_reason_is_sdk_error():
    assert isinstance(map_error(None, None, None), SdkError)


def test_non_permission_error_is_not_permission_denied():
    assert not is_permission_denied(map_error("host_error", None, "x"))
