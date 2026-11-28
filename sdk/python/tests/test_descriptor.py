import sys, pathlib, json
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "src"))

from reeve_plugin.descriptor import (
    PluginDescriptor, PortDef, BlockDescriptor, ConfigField, PluginKind, SCHEMA_VERSION,
)


def test_schema_version():
    assert SCHEMA_VERSION == "1.0.0"


def test_block_descriptor_serializes_camelcase():
    block = BlockDescriptor(
        block_type_id="hello",
        display_name="Hello",
        description="Greets a name.",
        category="Example",
        inputs=[PortDef.required("name", "Name", "String")],
        outputs=[PortDef.required("greeting", "Greeting", "String")],
        is_idempotent=True,
    )
    d = PluginDescriptor.block("Hello", [block])
    obj = json.loads(d.to_json())
    assert obj["schemaVersion"] == "1.0.0"
    assert obj["kind"] == "block"
    assert obj["displayName"] == "Hello"
    assert obj["workflowBlocks"][0]["blockTypeId"] == "hello"
    assert obj["workflowBlocks"][0]["inputs"][0]["name"] == "name"
    assert obj["workflowBlocks"][0]["inputs"][0]["valueType"] == "String"
    assert obj["workflowBlocks"][0]["inputs"][0]["isRequired"] is True
    assert obj["workflowBlocks"][0]["isIdempotent"] is True


def test_notification_sink_kind_and_peer_flag():
    d = PluginDescriptor.notification_sink("Webhook").expose_peer_call()
    obj = json.loads(d.to_json())
    assert obj["kind"] == "notificationSink"
    assert obj["exposesPeerCall"] is True


def test_requested_permissions_passthrough():
    d = PluginDescriptor.notification_sink("Webhook", requested_permissions=["http.outbound"])
    obj = json.loads(d.to_json())
    assert obj["requestedPermissions"] == ["http.outbound"]


def test_empty_sink_omits_optional_keys_but_keeps_workflow_blocks():
    d = PluginDescriptor.notification_sink("Webhook")
    obj = json.loads(d.to_json())
    assert "configSchema" not in obj
    assert "exposesPeerCall" not in obj
    assert "workflowBlocks" in obj
    assert obj["workflowBlocks"] == []


def test_config_field_sensitive_and_default_value_serialized():
    cf = ConfigField(name="token", label="Token", sensitive=True, default_value="x")
    d = cf.to_dict()
    assert d["sensitive"] is True
    assert d["defaultValue"] == "x"
    assert d["name"] == "token"
    assert d["label"] == "Token"


def test_config_field_omits_sensitive_and_default_when_absent():
    cf = ConfigField(name="host", label="Host")
    d = cf.to_dict()
    assert "sensitive" not in d
    assert "defaultValue" not in d
    assert "description" not in d
    assert "required" in d
    assert d["type"] == "string"


def test_config_field_text_factory_matches_rust():
    """ConfigField.text mirrors Rust ConfigField::text — wire type is "string"."""
    cf = ConfigField.text("url", "Webhook URL", True)
    d = cf.to_dict()
    assert d["name"] == "url"
    assert d["label"] == "Webhook URL"
    assert d["type"] == "string"
    assert d["required"] is True
    assert "sensitive" not in d


def test_config_field_text_required_defaults_false():
    assert ConfigField.text("x", "X").required is False


def test_config_field_with_description_chains():
    cf = ConfigField.text("Topics", "Subscribe topics", True).with_description("Comma-separated")
    d = cf.to_dict()
    assert d["description"] == "Comma-separated"
    assert d["type"] == "string"


def test_plugin_kind_string_values():
    assert PluginKind.BLOCK == "block"
    assert PluginKind.NOTIFICATION_SINK == "notificationSink"
    assert PluginKind.HTTP_ENDPOINT == "httpEndpoint"
    assert PluginKind.TRIGGER == "trigger"
    assert PluginKind.MQTT_SUBSCRIBER == "mqttSubscriber"
    assert PluginKind.DEVICE_DRIVER == "deviceDriver"
