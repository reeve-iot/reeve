import sys
import pathlib
import ast
import pytest

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "src"))

from reeve_plugin import scaffold


def _toplevel_defs(src):
    tree = ast.parse(src)
    return [n.name for n in tree.body if isinstance(n, ast.FunctionDef)]



def test_block_world_is_valid_python():
    src = scaffold.render("workflow-block")
    ast.parse(src)


def test_block_world_has_host_log():
    src = scaffold.render("workflow-block")
    assert "__host_log" in src


def test_block_world_has_no_gated_imports():
    src = scaffold.render("workflow-block")
    assert "__host_cache_get" not in src


def test_block_world_has_describe_and_execute():
    src = scaffold.render("workflow-block")
    defs = _toplevel_defs(src)
    assert "describe" in defs
    assert "execute" in defs


def test_block_world_uses_descriptor_block_not_workflow_block():
    """_describe must call reeve.PluginDescriptor.block( not .workflow_block(."""
    src = scaffold.render("workflow-block")
    assert "reeve.PluginDescriptor.block(" in src
    assert "PluginDescriptor.workflow_block(" not in src


def test_block_world_describe_references_blockdescriptor():
    """The generated _describe skeleton must reference reeve.BlockDescriptor."""
    src = scaffold.render("workflow-block")
    assert "reeve.BlockDescriptor(" in src


def test_block_world_describe_references_portdef():
    """The generated _describe skeleton must reference reeve.PortDef.required."""
    src = scaffold.render("workflow-block")
    assert "reeve.PortDef.required(" in src



def test_notification_sink_is_valid_python():
    src = scaffold.render("notification-sink")
    ast.parse(src)


def test_notification_sink_has_full_cap_imports():
    src = scaffold.render("notification-sink")
    for op in ["__host_log", "__host_cache_get", "__host_http_fetch",
               "__host_oauth_client_get_token"]:
        assert op in src, f"{op} missing from notification-sink scaffold"


def test_notification_sink_has_correct_exports():
    src = scaffold.render("notification-sink")
    defs = _toplevel_defs(src)
    for exp in ["describe", "send", "test", "handle_peer_call"]:
        assert exp in defs, f"export '{exp}' missing from notification-sink scaffold"


def test_notification_sink_has_bind_host_imports():
    src = scaffold.render("notification-sink")
    assert "bind_host_imports(globals())" in src


def test_notification_sink_descriptor_uses_notification_sink_builder():
    src = scaffold.render("notification-sink")
    assert "reeve.PluginDescriptor.notification_sink(" in src



WORLDS = [
    "workflow-block",
    "notification-sink",
    "http-endpoint",
    "trigger",
    "mqtt-subscriber",
    "device-driver",
]

WORLD_EXPECTED_BUILDER = {
    "workflow-block": "reeve.PluginDescriptor.block(",
    "notification-sink": "reeve.PluginDescriptor.notification_sink(",
    "http-endpoint": "reeve.PluginDescriptor.http_endpoint(",
    "trigger": "reeve.PluginDescriptor.trigger(",
    "mqtt-subscriber": "reeve.PluginDescriptor.mqtt_subscriber(",
    "device-driver": "reeve.PluginDescriptor.device_driver(",
}


@pytest.mark.parametrize("world", WORLDS)
def test_all_worlds_are_valid_python(world):
    src = scaffold.render(world)
    ast.parse(src)


@pytest.mark.parametrize("world", WORLDS)
def test_all_worlds_use_real_reeve_builder(world):
    """Callback skeleton references only real PluginDescriptor builders."""
    src = scaffold.render(world)
    expected = WORLD_EXPECTED_BUILDER[world]
    assert expected in src, (
        f"world {world!r}: expected '{expected}' in generated source"
    )



def test_device_driver_execute_uses_handle_command():
    """device-driver execute() carries a raw DriverCommand, so it must wire through
    handle_command (single-arg _execute), NOT the block handle_execute."""
    src = scaffold.render("device-driver")
    assert "reeve.exports.handle_command(_execute)" in src
    assert "reeve.exports.handle_execute(_execute)" not in src
    assert "def _execute(command_json):" in src


def test_workflow_block_execute_still_uses_handle_execute():
    src = scaffold.render("workflow-block")
    assert "reeve.exports.handle_execute(_execute)" in src
    assert "def _execute(block_type_id, inputs):" in src



def test_import_stub_order_is_deterministic():
    a = scaffold.render("notification-sink")
    b = scaffold.render("notification-sink")
    assert a == b



def test_unknown_world_raises_value_error():
    with pytest.raises(ValueError):
        scaffold.render("nope")



def test_main_writes_valid_python_to_file(tmp_path):
    from reeve_plugin.__main__ import main

    out = tmp_path / "p.py"
    main(["scaffold", "notification-sink", "-o", str(out)])
    assert out.exists()
    src = out.read_text(encoding="utf-8")
    ast.parse(src)
