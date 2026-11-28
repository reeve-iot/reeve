"""Plugin descriptor types. Serialize to the exact camelCase wire the host parses
(mirrors sdk/rust/src/descriptor.rs and sdk/go/reeve/descriptor.go).

Field-name mapping (authoritative from Rust serde camelCase + Go json tags):
  PortDef:          name, displayName, valueType, isRequired
  ConfigField:      name, label, type, required, sensitive?, defaultValue?, description?
  BlockDescriptor:  blockTypeId, displayName, description?, category?,
                    inputs, outputs, isIdempotent
  PluginDescriptor: schemaVersion, kind, displayName, description?, category?,
                    configSchema?, requestedPermissions?, requestedDeviceTypes?,
                    workflowBlocks (always present), exposesPeerCall?
"""
from __future__ import annotations
import json
from dataclasses import dataclass, field
from typing import Any, Dict, List, Optional

SCHEMA_VERSION = "1.0.0"


class PluginKind:
    BLOCK = "block"
    NOTIFICATION_SINK = "notificationSink"
    HTTP_ENDPOINT = "httpEndpoint"
    TRIGGER = "trigger"
    MQTT_SUBSCRIBER = "mqttSubscriber"
    DEVICE_DRIVER = "deviceDriver"


@dataclass
class PortDef:
    """One workflow block port (input or output).

    Wire: {"name", "displayName", "valueType", "isRequired"}
    valueType mirrors the host PortValueType by name (e.g. "String", "Number",
    "Boolean", "Device", "Scene"). Case-sensitive and version-stable. A collection
    is written with its brackets — "Collection<Device>", and "Collection<Any>" for
    a collection of anything.
    The field is required: an empty valueType is not a default, and the plugin is
    declined when it loads.
    """
    name: str
    display_name: str
    value_type: str
    is_required: bool = True

    @classmethod
    def required(cls, name: str, display_name: str, value_type: str) -> "PortDef":
        return cls(name=name, display_name=display_name, value_type=value_type, is_required=True)

    @classmethod
    def optional(cls, name: str, display_name: str, value_type: str) -> "PortDef":
        return cls(name=name, display_name=display_name, value_type=value_type, is_required=False)

    def to_dict(self) -> Dict[str, Any]:
        return {
            "name": self.name,
            "displayName": self.display_name,
            "valueType": self.value_type,
            "isRequired": self.is_required,
        }


@dataclass
class ConfigField:
    """One plugin configuration field (drives install/config UI for non-block kinds).

    Wire: {"name", "label", "type", "required", "sensitive"?, "defaultValue"?, "description"?}
    sensitive, defaultValue, description are OMITTED when empty/None.
    type defaults to "string"; required defaults to False (always emitted).
    """
    name: str
    label: str
    type: str = "string"
    required: bool = False
    sensitive: Optional[bool] = None
    default_value: Optional[str] = None
    description: Optional[str] = None

    @classmethod
    def text(cls, name: str, label: str, required: bool = False) -> "ConfigField":
        """A plain text field (wire type ``"string"``). Mirrors Rust ``ConfigField::text``.

        Chain :meth:`with_description` to attach help text.
        """
        return cls(name=name, label=label, type="string", required=required)

    def with_description(self, description: str) -> "ConfigField":
        """Attach help text (chaining). Mirrors Rust ``ConfigField::with_description``."""
        self.description = description
        return self

    def to_dict(self) -> Dict[str, Any]:
        base: Dict[str, Any] = {
            "name": self.name,
            "label": self.label,
            "type": self.type,
            "required": self.required,
        }
        if self.sensitive is not None:
            base["sensitive"] = self.sensitive
        if self.default_value is not None:
            base["defaultValue"] = self.default_value
        if self.description is not None:
            base["description"] = self.description
        return base


@dataclass
class BlockDescriptor:
    """Descriptor for one workflow block a module exports.

    Wire: {"blockTypeId", "displayName", "description"?, "category"?,
           "inputs":[PortDef], "outputs":[PortDef], "isIdempotent"}
    description and category are OMITTED when None.
    """
    block_type_id: str
    display_name: str
    description: Optional[str] = None
    category: Optional[str] = None
    inputs: List[PortDef] = field(default_factory=list)
    outputs: List[PortDef] = field(default_factory=list)
    is_idempotent: bool = False

    def to_dict(self) -> Dict[str, Any]:
        base: Dict[str, Any] = {
            "blockTypeId": self.block_type_id,
            "displayName": self.display_name,
        }
        if self.description is not None:
            base["description"] = self.description
        if self.category is not None:
            base["category"] = self.category
        base["inputs"] = [p.to_dict() for p in self.inputs]
        base["outputs"] = [p.to_dict() for p in self.outputs]
        base["isIdempotent"] = self.is_idempotent
        return base


@dataclass
class PluginDescriptor:
    """Static presentation + behaviour metadata reported by describe().

    Wire: {"schemaVersion", "kind", "displayName", "description"?, "category"?,
           "configSchema"?[omit-empty], "requestedPermissions"?[omit-empty],
           "requestedDeviceTypes"?[omit-empty], "workflowBlocks"[always],
           "exposesPeerCall"?[omit-false]}

    Build via classmethods: block(), notification_sink(), http_endpoint(),
    trigger(), mqtt_subscriber(), device_driver().
    Chain: expose_peer_call(), and pass keyword args (description, category,
    config_schema, requested_permissions, requested_device_types) to builders.
    """
    kind: str
    display_name: str
    description: Optional[str] = None
    category: Optional[str] = None
    config_schema: List[ConfigField] = field(default_factory=list)
    requested_permissions: List[str] = field(default_factory=list)
    requested_device_types: List[str] = field(default_factory=list)
    workflow_blocks: List[BlockDescriptor] = field(default_factory=list)
    exposes_peer_call: bool = False
    schema_version: str = SCHEMA_VERSION


    @classmethod
    def block(cls, display_name: str, blocks: List[BlockDescriptor], **kw) -> "PluginDescriptor":
        return cls(kind=PluginKind.BLOCK, display_name=display_name, workflow_blocks=blocks, **kw)

    @classmethod
    def notification_sink(cls, display_name: str, **kw) -> "PluginDescriptor":
        return cls(kind=PluginKind.NOTIFICATION_SINK, display_name=display_name, **kw)

    @classmethod
    def http_endpoint(cls, display_name: str, **kw) -> "PluginDescriptor":
        return cls(kind=PluginKind.HTTP_ENDPOINT, display_name=display_name, **kw)

    @classmethod
    def trigger(cls, display_name: str, **kw) -> "PluginDescriptor":
        return cls(kind=PluginKind.TRIGGER, display_name=display_name, **kw)

    @classmethod
    def mqtt_subscriber(cls, display_name: str, **kw) -> "PluginDescriptor":
        return cls(kind=PluginKind.MQTT_SUBSCRIBER, display_name=display_name, **kw)

    @classmethod
    def device_driver(cls, display_name: str, **kw) -> "PluginDescriptor":
        return cls(kind=PluginKind.DEVICE_DRIVER, display_name=display_name, **kw)


    def expose_peer_call(self) -> "PluginDescriptor":
        """Opt this module into peer-RPC (plugins.invoke). Returns self for chaining."""
        self.exposes_peer_call = True
        return self


    def to_dict(self) -> Dict[str, Any]:
        d: Dict[str, Any] = {
            "schemaVersion": self.schema_version,
            "kind": self.kind,
            "displayName": self.display_name,
        }
        if self.description is not None:
            d["description"] = self.description
        if self.category is not None:
            d["category"] = self.category
        if self.config_schema:
            d["configSchema"] = [c.to_dict() for c in self.config_schema]
        if self.requested_permissions:
            d["requestedPermissions"] = list(self.requested_permissions)
        if self.requested_device_types:
            d["requestedDeviceTypes"] = list(self.requested_device_types)
        d["workflowBlocks"] = [b.to_dict() for b in self.workflow_blocks]
        if self.exposes_peer_call:
            d["exposesPeerCall"] = True
        return d

    def to_json(self) -> str:
        """Compact JSON string, byte-compatible with the Rust/Go wire."""
        return json.dumps(self.to_dict(), separators=(",", ":"))
