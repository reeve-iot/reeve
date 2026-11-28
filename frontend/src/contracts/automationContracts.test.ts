import { describe, expect, it } from 'vitest'
import {
  automationSummaryResponseSchema,
  bundleBulkImportResultSchema,
  compilationProblemSchema,
  createWorkflowResponseSchema,
  folderIdOfMetadata,
  folderMetadataOf,
  importedWorkflowPublicationSchema,
  updateWorkflowResponseSchema,
  workflowExecutionDetailResponseSchema,
  workflowExecutionResponseSchema,
  workflowSaveNotPublishedProblemSchema,
  workflowSummaryResponseSchema,
} from './automationContracts'
import { blueprintRollbackResponseSchema, installBlueprintResponseSchema } from './blueprintContracts'
import {
  blockConfigFieldResponseSchema,
  blockPortResponseSchema,
  triggerTypeResponseSchema,
  workflowBlockTypeResponseSchema,
  workflowDiffResponseSchema,
} from './generated/automations'

const VALID_SUMMARY = {
  id: 'f1f1f1f1-f1f1-4f1f-8f1f-f1f1f1f1f1f1',
  name: 'Morning Routine',
  description: null,
  hostMetadata: null,
  isEnabled: true,
  hasInputParameters: false,
  hasOutputParameters: false,
  hasImportWarnings: false,
  updatedAtUtc: '2026-03-31T18:00:00Z',
  lastExecutedAtUtc: null,
  executionCount: 0,
  lastExecutionStatus: null,
}

describe('response schemas echo a valid payload', () => {
  it.each([
    [
      'blockPortResponseSchema',
      blockPortResponseSchema,
      { name: 'input', displayName: 'Input', type: 'string', isRequired: true, allowedValues: null },
    ],
    [
      'blockConfigFieldResponseSchema',
      blockConfigFieldResponseSchema,
      {
        name: 'delay',
        label: 'Delay (ms)',
        type: 'number',
        required: false,
        defaultValue: '1000',
        description: 'How long to wait',
      },
    ],
    [
      'triggerTypeResponseSchema',
      triggerTypeResponseSchema,
      {
        triggerTypeId: 'state-change',
        displayName: 'State Change',
        description: 'Triggered when a device state changes',
        configurationSchema: [],
      },
    ],
    ['workflowSummaryResponseSchema', workflowSummaryResponseSchema, VALID_SUMMARY],
  ] as const)('%s parses valid data', (_name, schema, data) => {
    expect(schema.parse(data)).toMatchObject(data)
  })

  it.each([
    ['blockPortResponseSchema', blockPortResponseSchema, { name: 'input' }],
    ['blockConfigFieldResponseSchema', blockConfigFieldResponseSchema, { name: 'delay' }],
  ] as const)('%s fails on missing required fields', (_name, schema, data) => {
    expect(() => schema.parse(data)).toThrow()
  })
})

describe('workflowBlockTypeResponseSchema', () => {
  it('parses valid data with defaults', () => {
    const data = {
      blockTypeId: 'delay-block',
      displayName: 'Delay',
      description: 'Waits for a duration',
      category: 'control',
      inputs: [],
      outputs: [],
    }
    const result = workflowBlockTypeResponseSchema.parse(data)
    expect(result.hasDynamicPorts).toBe(false)
    expect(result.configurationSchema).toEqual([])
    expect(result.subCanvasNames).toEqual([])
  })
})

describe('workflowSummaryResponseSchema', () => {
  it('fails when id is not a valid UUID', () => {
    const data = {
      id: 'not-a-uuid',
      name: 'Morning Routine',
      description: null,
      hostMetadata: null,
      isEnabled: true,
      hasInputParameters: false,
      hasOutputParameters: false,
      hasImportWarnings: false,
      updatedAtUtc: '2026-03-31T18:00:00Z',
      lastExecutedAtUtc: null,
      executionCount: 0,
      lastExecutionStatus: null,
    }
    expect(() => workflowSummaryResponseSchema.parse(data)).toThrow()
  })
})

describe('workflowDiffResponseSchema', () => {
  it('parses a body of the library shape, including a sub-canvas change, without loss', () => {
    const body = {
      addedNodes: [
        { id: 'n-added', blockTypeId: 'SetDeviceState', name: '', canvasPath: [] },
      ],
      removedNodes: [],
      modifiedNodes: [
        {
          id: 'n-modified',
          configChanges: { Url: { from: '"a"', to: '"b"' } },
          errorPolicyChanged: false,
          retryPolicyChanged: false,
          canvasPath: [{ nodeId: 'container-1', subCanvas: 'Then' }],
          changedFields: ['configuration'],
        },
      ],
      addedEdges: [],
      removedEdges: [
        {
          id: 'e-removed',
          sourceNodeId: 'n1',
          targetNodeId: 'n2',
          mappingsJson: '[]',
          canvasPath: [{ nodeId: 'container-1', subCanvas: 'Then' }],
        },
      ],
      parameterChanges: { added: [], removed: [], modified: [] },
      modifiedCanvases: [
        { canvasPath: [{ nodeId: 'container-1', subCanvas: 'Then' }], changedFields: ['nodes'] },
      ],
      outputParameterChanges: { added: ['Result'], removed: [], modified: [] },
    }

    const parsed = workflowDiffResponseSchema.parse(body)

    expect(parsed).toEqual(body)
    expect(parsed.modifiedNodes[0]!.canvasPath).toEqual([{ nodeId: 'container-1', subCanvas: 'Then' }])
    expect(parsed.removedEdges[0]!.canvasPath).toEqual([{ nodeId: 'container-1', subCanvas: 'Then' }])
    expect(parsed.modifiedCanvases).toEqual(body.modifiedCanvases)
    expect(parsed.outputParameterChanges).toEqual(body.outputParameterChanges)
  })

  it('fails when a node carries no canvasPath, since the library always sends one', () => {
    const node = { id: 'n1', blockTypeId: 'SetDeviceState', name: '' }
    expect(() => workflowDiffResponseSchema.parse({
      addedNodes: [node], removedNodes: [], modifiedNodes: [], addedEdges: [], removedEdges: [],
      parameterChanges: { added: [], removed: [], modified: [] },
      modifiedCanvases: [], outputParameterChanges: { added: [], removed: [], modified: [] },
    })).toThrow()
  })

  const emptyBody = () => ({
    addedNodes: [], removedNodes: [], modifiedNodes: [], addedEdges: [], removedEdges: [],
    parameterChanges: { added: [], removed: [], modified: [] },
    modifiedCanvases: [], outputParameterChanges: { added: [], removed: [], modified: [] },
  })

  it('fails when an edge carries no canvasPath, since the library always sends one', () => {
    const edge = { id: 'e1', sourceNodeId: 'n1', targetNodeId: 'n2', mappingsJson: '[]' }
    expect(() => workflowDiffResponseSchema.parse({ ...emptyBody(), addedEdges: [edge] })).toThrow()
  })

  it('fails when a canvas step carries no subCanvas, since a bare node id is not a canvas', () => {
    const node = { id: 'n1', blockTypeId: 'SetDeviceState', name: '', canvasPath: [{ nodeId: 'container-1' }] }
    expect(() => workflowDiffResponseSchema.parse({ ...emptyBody(), addedNodes: [node] })).toThrow()
  })

  it('fails when a modified canvas carries no changedFields, since a canvas with nothing changed is not reported', () => {
    const canvas = { canvasPath: [] }
    expect(() => workflowDiffResponseSchema.parse({ ...emptyBody(), modifiedCanvases: [canvas] })).toThrow()
  })

  it('fails when the response carries no modifiedCanvases, since the library always sends the list', () => {
    const body: Record<string, unknown> = emptyBody()
    delete body.modifiedCanvases
    expect(() => workflowDiffResponseSchema.parse(body)).toThrow()
  })

  it('fails when the response carries no outputParameterChanges, since the library always sends the list', () => {
    const body: Record<string, unknown> = emptyBody()
    delete body.outputParameterChanges
    expect(() => workflowDiffResponseSchema.parse(body)).toThrow()
  })
})

describe('automationSummaryResponseSchema', () => {
  it('parses valid data', () => {
    const data = {
      id: 'f2f2f2f2-f2f2-4f2f-8f2f-f2f2f2f2f2f2',
      name: 'Night Mode',
      description: 'Activates night scene',
      folderId: null,
      workflowId: 'f1f1f1f1-f1f1-4f1f-8f1f-f1f1f1f1f1f1',
      workflowName: 'Morning Routine',
      isEnabled: true,
      isDebugMode: false,
      triggerCount: 1,
      updatedAtUtc: '2026-03-31T18:00:00Z',
      modelFindingCount: 2,
      modelDisabled: true,
    }
    expect(automationSummaryResponseSchema.parse(data)).toMatchObject(data)
  })

  it('defaults model finding fields for responses from older backends', () => {
    const parsed = automationSummaryResponseSchema.parse({
      id: 'f2f2f2f2-f2f2-4f2f-8f2f-f2f2f2f2f2f2',
      name: 'Night Mode', description: null, folderId: null,
      workflowId: 'f1f1f1f1-f1f1-4f1f-8f1f-f1f1f1f1f1f1', workflowName: 'Routine',
      isEnabled: true, isDebugMode: false, triggerCount: 0, updatedAtUtc: '2026-03-31T18:00:00Z',
    })

    expect(parsed.modelFindingCount).toBe(0)
    expect(parsed.modelDisabled).toBe(false)
  })
})

const WF_ID = '6b1a0000-0000-4000-8000-000000000001'
const VERSION_ID = '9c4a0000-0000-4000-8000-000000000002'
const USER_ID = '11111111-0000-4000-8000-000000000001'

const workflowBody = (overrides: Record<string, unknown> = {}) => ({
  id: WF_ID,
  name: 'B',
  description: null,
  hostMetadata: null,
  definitionJson: '{"nodes":[],"edges":[]}',
  inputParametersJson: '[]',
  outputParametersJson: '[]',
  hasImportWarnings: false,
  importWarningsJson: null,
  createdByUserId: USER_ID,
  createdAtUtc: '2026-09-28T10:00:00Z',
  updatedAtUtc: '2026-09-28T10:00:00Z',
  currentVersionId: null,
  draftVersionId: VERSION_ID,
  currentVersionNumber: null,
  draftVersionNumber: 1,
  revision: 3,
  ...overrides,
})

const diagnostic = {
  ruleId: 'expression-out-of-scope',
  message: "Expression reads 'x', which is not in scope.",
  nodeId: 'n1',
  portName: 'Value',
  canvasPath: [{ nodeId: 'ifelse-1', branchName: 'Then' }],
  blockSource: null,
}

const saveMembers = (outcome: string, overrides: Record<string, unknown> = {}) => {
  const writesNoText = outcome === 'Unchanged' || outcome === 'DraftUnchanged'
  return {
    outcome,
    versionId: writesNoText ? null : VERSION_ID,
    versionNumber: writesNoText ? null : 1,
    diagnostics: outcome === 'DraftDoesNotCompile' ? [diagnostic] : [],
    versionPublished: outcome === 'Published',
    publishDeferred: outcome === 'PublishDeferred',
    ...overrides,
  }
}

const OUTCOMES = [
  'Unchanged',
  'DraftUnchanged',
  'Published',
  'DraftDoesNotCompile',
  'DraftCompiles',
  'DraftNotJudged',
  'PublishDeferred',
] as const

describe('createWorkflowResponseSchema', () => {
  it('reads a 201 that published', () => {
    const body = { workflow: workflowBody({ currentVersionId: VERSION_ID, draftVersionId: null }), droppedSecrets: [], ...saveMembers('Published') }
    const parsed = createWorkflowResponseSchema.parse(body)
    expect(parsed.outcome).toBe('Published')
    expect(parsed.workflow.id).toBe(WF_ID)
    expect(parsed.versionId).toBe(VERSION_ID)
  })

  it('reads a 201 stored as a draft that does not compile, with each diagnostic whole', () => {
    const parsed = createWorkflowResponseSchema.parse({ workflow: workflowBody(), droppedSecrets: [], ...saveMembers('DraftDoesNotCompile') })
    expect(parsed.outcome).toBe('DraftDoesNotCompile')
    expect(parsed.diagnostics).toEqual([diagnostic])
  })

  it('refuses a body with no outcome, which is not a workflow response', () => {
    expect(() => createWorkflowResponseSchema.parse(workflowBody())).toThrow()
  })

  it('refuses an outcome outside the seven', () => {
    expect(() => createWorkflowResponseSchema.parse({ workflow: workflowBody(), droppedSecrets: [], ...saveMembers('Published', { outcome: 'Saved' }) })).toThrow()
  })
})

describe('updateWorkflowResponseSchema', () => {
  it.each(OUTCOMES)('reads the %s answer with the members its outcome gives', (outcome) => {
    const body = { workflow: workflowBody(), cascade: null, ...saveMembers(outcome) }
    expect(updateWorkflowResponseSchema.parse(body)).toMatchObject(body)
  })

  it('refuses diagnostics on an outcome that reached no verdict of "does not compile"', () => {
    expect(() => updateWorkflowResponseSchema.parse({
      workflow: workflowBody(), cascade: null, ...saveMembers('DraftNotJudged', { diagnostics: [diagnostic] }),
    })).toThrow()
  })

  it('refuses a draft that does not compile but names no reason', () => {
    expect(() => updateWorkflowResponseSchema.parse({
      workflow: workflowBody(), cascade: null, ...saveMembers('DraftDoesNotCompile', { diagnostics: [] }),
    })).toThrow()
  })

  it('refuses versionPublished that disagrees with the outcome', () => {
    expect(() => updateWorkflowResponseSchema.parse({
      workflow: workflowBody(), cascade: null, ...saveMembers('DraftCompiles', { versionPublished: true }),
    })).toThrow()
  })

  it('refuses publishDeferred that disagrees with the outcome', () => {
    expect(() => updateWorkflowResponseSchema.parse({
      workflow: workflowBody(), cascade: null, ...saveMembers('Published', { publishDeferred: true }),
    })).toThrow()
  })

  it('refuses a version id on an answer that wrote no text, and none on one that did', () => {
    expect(() => updateWorkflowResponseSchema.parse({
      workflow: workflowBody(), cascade: null, ...saveMembers('Unchanged', { versionId: VERSION_ID, versionNumber: 1 }),
    })).toThrow()
    expect(() => updateWorkflowResponseSchema.parse({
      workflow: workflowBody(), cascade: null, ...saveMembers('DraftCompiles', { versionId: null, versionNumber: null }),
    })).toThrow()
  })

  it('refuses a version number without its id', () => {
    expect(() => updateWorkflowResponseSchema.parse({
      workflow: workflowBody(), cascade: null, ...saveMembers('DraftCompiles', { versionNumber: null }),
    })).toThrow()
  })

  it('refuses a diagnostic without its canvasPath, since the root canvas is sent as []', () => {
    const { canvasPath: _dropped, ...withoutPath } = diagnostic
    void _dropped
    expect(() => updateWorkflowResponseSchema.parse({
      workflow: workflowBody(), cascade: null, ...saveMembers('DraftDoesNotCompile', { diagnostics: [withoutPath] }),
    })).toThrow()
  })
})

describe('workflowSaveNotPublishedProblemSchema (503, the save is stored and the publish is owed)', () => {
  const body = {
    title: 'Service Unavailable',
    status: 503,
    detail: `The save is stored as the draft of workflow '${WF_ID}', and publishing it could not be finished. Publish the draft again later.`,
    instance: '/api/workflows',
    traceId: '0HN',
    workflow: workflowBody(),
    droppedSecrets: [],
    ...saveMembers('PublishDeferred'),
  }

  it('reads the stored draft it names', () => {
    const parsed = workflowSaveNotPublishedProblemSchema.parse(body)
    expect(parsed.workflow.id).toBe(WF_ID)
    expect(parsed.versionId).toBe(VERSION_ID)
    expect(parsed.detail).toBe(body.detail)
  })

  it('refuses a 503 whose outcome is not PublishDeferred', () => {
    expect(() => workflowSaveNotPublishedProblemSchema.parse({ ...body, ...saveMembers('DraftNotJudged') })).toThrow()
  })

  it('refuses the unanswered 503, which carries no save', () => {
    expect(() => workflowSaveNotPublishedProblemSchema.parse({
      title: 'Service Unavailable', status: 503, detail: 'Whether … compiles could not be answered.',
    })).toThrow()
  })
})

describe('compilationProblemSchema (400, does not compile)', () => {
  it('reads the diagnostics beside the detail', () => {
    const body = {
      title: 'Bad Request', status: 400,
      detail: 'The workflow does not compile: 1 problem(s), the first is block-type-unknown: …',
      instance: `/api/workflows/${WF_ID}/publish`, traceId: '0HN',
      diagnostics: [{ ...diagnostic, ruleId: 'block-type-unknown', portName: null, canvasPath: [] }],
    }
    expect(compilationProblemSchema.parse(body).diagnostics[0]!.ruleId).toBe('block-type-unknown')
  })

  it('refuses the unreadable-text 400, which names no diagnostics', () => {
    expect(() => compilationProblemSchema.parse({ status: 400, detail: 'The workflow is invalid: …' })).toThrow()
  })
})

describe('the import-style doors carry the same save members', () => {
  it('reads a bundle import with one entry per workflow', () => {
    const entry = { workflowId: WF_ID, workflowName: 'Porch', droppedSecrets: [], ...saveMembers('DraftDoesNotCompile') }
    const parsed = bundleBulkImportResultSchema.parse({ workflowIds: [WF_ID], sceneIds: [], workflows: [entry] })
    expect(parsed.workflows).toEqual([entry])
  })

  it('refuses a bundle entry whose members disagree with its outcome', () => {
    expect(() => importedWorkflowPublicationSchema.parse({ workflowId: WF_ID, workflowName: null, droppedSecrets: [], ...saveMembers('Published', { versionPublished: false }) })).toThrow()
  })

  it('reads a blueprint install that stayed a draft', () => {
    const body = {
      workflowId: WF_ID, workflowName: 'Porch', requiresScriptApproval: false, scriptNodeIds: [], droppedSecrets: [],
      ...saveMembers('PublishDeferred'),
    }
    expect(installBlueprintResponseSchema.parse(body)).toEqual(body)
  })

  const drop = { canvasPath: '', nodeId: 'http-1', input: 'Headers', key: 'Authorization', edgeId: null, reason: 'masked' }

  it('reads the secrets an import left out, on every door that reports them', () => {
    const entry = { workflowId: WF_ID, workflowName: 'Porch', droppedSecrets: [drop], ...saveMembers('Published') }
    expect(importedWorkflowPublicationSchema.parse(entry).droppedSecrets).toEqual([drop])
    expect(createWorkflowResponseSchema.parse({ workflow: workflowBody(), droppedSecrets: [drop], ...saveMembers('Published') }).droppedSecrets).toEqual([drop])
    expect(installBlueprintResponseSchema.parse({
      workflowId: WF_ID, workflowName: 'Porch', requiresScriptApproval: false, scriptNodeIds: [], droppedSecrets: [{ ...drop, edgeId: 'e1' }],
      ...saveMembers('Published'),
    }).droppedSecrets[0]!.edgeId).toBe('e1')
    expect(blueprintRollbackResponseSchema.parse({
      workflowId: WF_ID, workflowName: 'Porch', fromVersion: '1.1.0', toVersion: '1.0.0', droppedSecrets: [drop], ...saveMembers('Published'),
    }).droppedSecrets).toEqual([drop])
  })

  it('refuses an answer that does not say whether secrets were left out', () => {
    expect(() => createWorkflowResponseSchema.parse({ workflow: workflowBody(), ...saveMembers('Published') })).toThrow()
    expect(() => importedWorkflowPublicationSchema.parse({ workflowId: WF_ID, workflowName: null, ...saveMembers('Published') })).toThrow()
    expect(() => installBlueprintResponseSchema.parse({
      workflowId: WF_ID, workflowName: 'Porch', requiresScriptApproval: false, scriptNodeIds: [], ...saveMembers('Published'),
    })).toThrow()
    expect(() => blueprintRollbackResponseSchema.parse({
      workflowId: WF_ID, workflowName: 'Porch', fromVersion: '1.1.0', toVersion: '1.0.0', ...saveMembers('Published'),
    })).toThrow()
  })

  it('reads a marketplace rollback', () => {
    const body = {
      workflowId: WF_ID, workflowName: 'Porch', fromVersion: '1.1.0', toVersion: '1.0.0', droppedSecrets: [], ...saveMembers('Unchanged'),
    }
    expect(blueprintRollbackResponseSchema.parse(body)).toEqual(body)
  })
})

describe('an execution refused at its start says why (failureReason)', () => {
  const execution = {
    id: '22222222-0000-4000-8000-000000000001',
    automationId: null,
    workflowId: WF_ID,
    triggerId: null,
    status: 'Failed',
    startedAtUtc: '2026-09-28T10:00:00Z',
    completedAtUtc: '2026-09-28T10:00:00Z',
    errorMessage: 'The workflow does not compile.',
    durationMs: 0,
  }

  it.each([
    'did-not-compile', 'compilation-unanswered', 'start-arguments-invalid', 'node-validation-refused', 'cancelled-by-upgrade', null,
  ])('reads failureReason %s on the list row and the detail', (failureReason) => {
    expect(workflowExecutionResponseSchema.parse({ ...execution, failureReason }).failureReason).toBe(failureReason)
    expect(workflowExecutionDetailResponseSchema.parse({ ...execution, failureReason, entries: [], steps: [] }).failureReason)
      .toBe(failureReason)
  })

  it('refuses a reason outside the five the library writes', () => {
    expect(() => workflowExecutionResponseSchema.parse({ ...execution, failureReason: 'timeout' })).toThrow()
  })
})

describe('a workflow folder in host metadata', () => {
  const summary = {
    id: 'f1f1f1f1-f1f1-4f1f-8f1f-f1f1f1f1f1f1', name: 'Morning Routine', description: null, isEnabled: true,
    hasInputParameters: false, hasOutputParameters: false, hasImportWarnings: false,
    updatedAtUtc: '2026-03-31T18:00:00Z', lastExecutedAtUtc: null, executionCount: 0, lastExecutionStatus: null,
  }
  const folder = 'f3f3f3f3-f3f3-4f3f-8f3f-f3f3f3f3f3f3'

  it('reads the folder a summary names and none when the metadata is null or lacks the key', () => {
    expect(folderIdOfMetadata(workflowSummaryResponseSchema.parse({ ...summary, hostMetadata: { folderId: folder } }).hostMetadata)).toBe(folder)
    expect(folderIdOfMetadata(workflowSummaryResponseSchema.parse({ ...summary, hostMetadata: null }).hostMetadata)).toBeNull()
    expect(folderIdOfMetadata({ other: 'x' })).toBeNull()
    expect(folderIdOfMetadata(undefined)).toBeNull()
  })

  it('refuses a summary whose metadata is not a map of text', () => {
    expect(() => workflowSummaryResponseSchema.parse({ ...summary, hostMetadata: { folderId: 1 } })).toThrow()
    expect(() => workflowSummaryResponseSchema.parse({ ...summary })).toThrow()
  })

  it('writes the folder as the one metadata key and no folder as null', () => {
    expect(folderMetadataOf(folder)).toEqual({ folderId: folder })
    expect(folderMetadataOf(null)).toBeNull()
    expect(folderMetadataOf('')).toBeNull()
  })
})
