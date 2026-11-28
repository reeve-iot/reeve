package reeve

// AbiVersion is the reeve:plugin schema/world version this SDK targets. It is the
// value stamped into PluginDescriptor.SchemaVersion by NewDescriptor and is
// cross-checked by the host against its supported range.
const AbiVersion = "1.0.0"

// PluginKind is the kind a module implements. The JSON wire values are camelCase
// ("block" | "notificationSink" | "httpEndpoint" | "trigger" | "mqttSubscriber" |
// "deviceDriver"), matching the host PluginDescriptor.kind (mapped by name).
type PluginKind string

const (
	KindBlock            PluginKind = "block"
	KindNotificationSink PluginKind = "notificationSink"
	KindHTTPEndpoint     PluginKind = "httpEndpoint"
	KindTrigger        PluginKind = "trigger"
	KindMqttSubscriber PluginKind = "mqttSubscriber"
	KindDeviceDriver   PluginKind = "deviceDriver"
)

// ConfigField is one plugin configuration field, driving the install/config UI for
// non-block plugin kinds (e.g. a notification sink's webhook URL).
type ConfigField struct {
	Name  string `json:"name"`
	Label string `json:"label"`
	Type         string `json:"type"`
	Required     bool   `json:"required"`
	Sensitive    bool   `json:"sensitive,omitempty"`
	DefaultValue string `json:"defaultValue,omitempty"`
	Description  string `json:"description,omitempty"`
}

// PortDef is one workflow block port (input or output) definition.
type PortDef struct {
	Name        string `json:"name"`
	DisplayName string `json:"displayName"`
	ValueType  string `json:"valueType"`
	IsRequired bool   `json:"isRequired"`
}

// WorkflowBlock describes one workflow block a module exports (block kind only).
type WorkflowBlock struct {
	BlockTypeID  string    `json:"blockTypeId"`
	DisplayName  string    `json:"displayName"`
	Description  string    `json:"description,omitempty"`
	Category     string    `json:"category,omitempty"`
	Inputs       []PortDef `json:"inputs"`
	Outputs      []PortDef `json:"outputs"`
	IsIdempotent bool      `json:"isIdempotent"`
}

// Security-relevant fields (RequestedPermissions, RequestedDeviceTypes) live in the
// signed manifest; if echoed here they MUST equal the manifest's, or the host rejects
// the module. SchemaVersion is defaulted to AbiVersion by NewDescriptor.
type PluginDescriptor struct {
	SchemaVersion        string          `json:"schemaVersion"`
	Kind                 PluginKind      `json:"kind"`
	DisplayName          string          `json:"displayName"`
	Description          string          `json:"description,omitempty"`
	Category             string          `json:"category,omitempty"`
	ConfigSchema         []ConfigField   `json:"configSchema,omitempty"`
	RequestedPermissions []string        `json:"requestedPermissions,omitempty"`
	RequestedDeviceTypes []string        `json:"requestedDeviceTypes,omitempty"`
	WorkflowBlocks       []WorkflowBlock `json:"workflowBlocks"`
	ExposesPeerCall bool `json:"exposesPeerCall,omitempty"`
}

// NewDescriptor builds a PluginDescriptor with SchemaVersion preset to AbiVersion and
// WorkflowBlocks initialised to a non-nil empty slice (the wire schema requires the
// "workflowBlocks" array to be present even for non-block kinds).
func NewDescriptor(kind PluginKind, displayName string) *PluginDescriptor {
	return &PluginDescriptor{
		SchemaVersion:  AbiVersion,
		Kind:           kind,
		DisplayName:    displayName,
		WorkflowBlocks: []WorkflowBlock{},
	}
}

// WithDescription sets the human-readable description.
func (d *PluginDescriptor) WithDescription(s string) *PluginDescriptor {
	d.Description = s
	return d
}

// WithCategory sets the marketplace category.
func (d *PluginDescriptor) WithCategory(s string) *PluginDescriptor {
	d.Category = s
	return d
}

// WithConfigSchema sets the install/config field schema.
func (d *PluginDescriptor) WithConfigSchema(fields ...ConfigField) *PluginDescriptor {
	d.ConfigSchema = fields
	return d
}

// WithRequestedPermissions echoes the manifest's requested permission codes.
func (d *PluginDescriptor) WithRequestedPermissions(codes ...string) *PluginDescriptor {
	d.RequestedPermissions = codes
	return d
}

// WithRequestedDeviceTypes echoes the manifest's requested device-type names.
func (d *PluginDescriptor) WithRequestedDeviceTypes(names ...string) *PluginDescriptor {
	d.RequestedDeviceTypes = names
	return d
}

// MUST then also export handle_peer_call (see reeve.HandlePeerCall). The payload/reply
// are an opaque contract between the two plugins. Mirrors Rust's expose_peer_call().
func (d *PluginDescriptor) ExposePeerCall() *PluginDescriptor {
	d.ExposesPeerCall = true
	return d
}

// AddBlock appends a workflow block (block kind only).
func (d *PluginDescriptor) AddBlock(b WorkflowBlock) *PluginDescriptor {
	d.WorkflowBlocks = append(d.WorkflowBlocks, b)
	return d
}
