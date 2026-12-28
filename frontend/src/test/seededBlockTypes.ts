import type { WorkflowBlockTypeResponse } from '../contracts/generated/automations'

const makeBlockType = (o: Partial<WorkflowBlockTypeResponse> & { blockTypeId: string }): WorkflowBlockTypeResponse => ({
  blockTypeId: o.blockTypeId,
  displayName: o.displayName ?? o.blockTypeId,
  description: '',
  category: o.category ?? 'Test',
  inputs: o.inputs ?? [],
  outputs: o.outputs ?? [],
  hasDynamicPorts: o.hasDynamicPorts ?? false,
  configurationSchema: o.configurationSchema ?? [],
  subCanvasNames: o.subCanvasNames ?? [],
  subCanvasInputs: o.subCanvasInputs ?? {},
  subCanvasOutputs: o.subCanvasOutputs ?? {},
  supportsDeclaredOutputs: o.supportsDeclaredOutputs ?? false,
  ...(o.typeParameters ? { typeParameters: o.typeParameters } : {}),
})

export const SEEDED_BLOCK_TYPES: WorkflowBlockTypeResponse[] = [
  makeBlockType({
    blockTypeId: 'IfElse',
    displayName: 'If / Else',
    category: 'Control Flow',
    inputs: [{ name: 'Condition', displayName: 'Condition', type: 'Boolean', isRequired: true }],
    configurationSchema: [
      {
        name: 'Condition', label: 'Condition', type: 'Boolean', required: false, defaultValue: 'false',
        description: 'A constant, or an expression such as expr: ${previous.read.Value} > 3.',
      },
    ],
    subCanvasNames: ['Then', 'Else'],
    subCanvasInputs: { Then: [], Else: [] },
    subCanvasOutputs: { Then: [], Else: [] },
  }),
  makeBlockType({
    blockTypeId: 'SetProperty',
    displayName: 'Set Property',
    category: 'Devices',
    inputs: [
      { name: 'Target', displayName: 'Property', type: 'Property<$T>', isRequired: true },
      { name: 'Value', displayName: 'Value', type: '$T', isRequired: true },
    ],
    outputs: [
      { name: 'Status', displayName: 'Status', type: 'String', isRequired: false },
      { name: 'CommandLogId', displayName: 'Command Log ID', type: 'String', isRequired: false },
    ],
    typeParameters: [{ name: 'T', constraints: [] }],
  }),
  makeBlockType({
    blockTypeId: 'GetProperty',
    displayName: 'Get Property',
    category: 'Devices',
    inputs: [{ name: 'Target', displayName: 'Property', type: 'Property<$T>', isRequired: true }],
    outputs: [{ name: 'Value', displayName: 'Value', type: '$T', isRequired: false }],
    typeParameters: [{ name: 'T', constraints: [] }],
  }),
  makeBlockType({
    blockTypeId: 'AdjustProperty',
    displayName: 'Adjust Property',
    category: 'Devices',
    inputs: [
      { name: 'Target', displayName: 'Property', type: 'Property<Number>', isRequired: true },
      { name: 'Delta', displayName: 'Delta', type: 'Number', isRequired: true },
      { name: 'Minimum', displayName: 'Minimum', type: 'Number?', isRequired: false },
      { name: 'Maximum', displayName: 'Maximum', type: 'Number?', isRequired: false },
      { name: 'InitialValue', displayName: 'Initial value', type: 'Number?', isRequired: false },
    ],
    outputs: [{ name: 'Value', displayName: 'Value', type: 'Number', isRequired: false }],
  }),
  makeBlockType({
    blockTypeId: 'WaitForProperty',
    displayName: 'Wait For Property',
    category: 'Devices',
    inputs: [
      { name: 'Target', displayName: 'Property', type: 'Property<$T>', isRequired: true },
      {
        name: 'Predicate', displayName: 'Predicate', type: 'Expression<Boolean>', isRequired: true,
        scopeVariables: [{ name: 'value', type: '$T' }],
      },
      { name: 'TimeoutSeconds', displayName: 'Timeout (s)', type: 'Int', isRequired: false },
    ],
    outputs: [
      { name: 'Outcome', displayName: 'Outcome (satisfied | timed_out)', type: 'String', isRequired: false },
      { name: 'Value', displayName: 'Value', type: '$T?', isRequired: false },
    ],
    typeParameters: [{ name: 'T', constraints: [] }],
    configurationSchema: [
      {
        name: 'Predicate', label: 'Predicate', type: 'String', required: false, defaultValue: null,
        description: "An expression over ${value}, the property's current value, that is true when the wait is over.",
      },
      {
        name: 'TimeoutSeconds', label: 'Timeout (seconds)', type: 'Int', required: false, defaultValue: '300',
        description: "Maximum seconds to wait. Resumes with outcome='timed_out' after this delay.",
      },
    ],
  }),
  makeBlockType({
    blockTypeId: 'ActivateScene',
    displayName: 'Activate Scene',
    category: 'Scenes',
    inputs: [{ name: 'Scene', displayName: 'Scene', type: 'Scene', isRequired: true }],
  }),
  makeBlockType({
    blockTypeId: 'SendNotification',
    displayName: 'Send Notification',
    category: 'Communication',
    inputs: [
      { name: 'Title', displayName: 'Title', type: 'String', isRequired: true },
      { name: 'Message', displayName: 'Message', type: 'String', isRequired: true },
      { name: 'Level', displayName: 'Level (info, warning, error)', type: 'String', isRequired: false },
    ],
    configurationSchema: [
      { name: 'Title', label: 'Title', type: 'String', required: false, defaultValue: null, description: null },
      { name: 'Message', label: 'Message', type: 'String', required: false, defaultValue: null, description: null },
      { name: 'Level', label: 'Level', type: 'String', required: false, defaultValue: 'info', description: null },
    ],
  }),
  makeBlockType({
    blockTypeId: 'GetDevices',
    displayName: 'Get Devices',
    category: 'Devices',
    inputs: [
      { name: 'Room', displayName: 'Room', type: 'Room', isRequired: false },
      { name: 'DeviceType', displayName: 'Device Type', type: 'String', isRequired: false },
    ],
    outputs: [{ name: 'Devices', displayName: 'Devices', type: 'Collection<Device>', isRequired: true }],
  }),
  makeBlockType({
    blockTypeId: 'IterateOver',
    displayName: 'Iterate Over',
    category: 'Control Flow',
    inputs: [{ name: 'Collection', displayName: 'Collection', type: 'Collection<$T>', isRequired: true }],
    outputs: [{ name: 'Results', displayName: 'Results', type: 'Collection<$R>', isRequired: false }],
    typeParameters: [{ name: 'T', constraints: [] }, { name: 'R', constraints: [] }],
    configurationSchema: [
      { name: 'MaxItems', label: 'Max Items', type: 'Int', required: false, defaultValue: '10000', description: 'Maximum number of items processed before iteration is aborted.' },
    ],
    subCanvasNames: ['Body'],
    subCanvasInputs: {
      Body: [
        { name: 'Index', displayName: 'Index', type: 'Int', isRequired: false },
        { name: 'Item', displayName: 'Item', type: '$T', isRequired: false },
      ],
    },
    subCanvasOutputs: {
      Body: [{ name: 'Result', displayName: 'Result', type: '$R', isRequired: false }],
    },
  }),
  makeBlockType({
    blockTypeId: 'SubWorkflow',
    displayName: 'Run Sub-Workflow',
    category: 'Workflow',
    inputs: [{ name: 'WorkflowId', displayName: 'Workflow ID', type: 'String', isRequired: true }],
    outputs: [],
    configurationSchema: [
      { name: 'WorkflowId', label: 'Workflow', type: 'String', required: false, defaultValue: null, description: 'The workflow this block runs.' },
    ],
  }),
]
