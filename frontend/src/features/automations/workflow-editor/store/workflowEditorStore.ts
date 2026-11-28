import { useContext, useState } from 'react'
import { useStore } from 'zustand'
import {
  PortTypeRegistryContext,
  WORKFLOW_INPUT_NODE_ID,
  WORKFLOW_OUTPUT_NODE_ID,
  WorkflowEditorStoreContext,
  createWorkflowEditorStore as createLibraryStore,
} from '@reeve-iot/workflow-core'
import type {
  PortTypeRegistry, ValidationFinding, WorkflowEditorState, WorkflowEditorStore, WorkflowEditorStoreOptions, WorkflowNode,
} from '@reeve-iot/workflow-core'
import { createDraftAnalysisSource } from '@reeve-iot/workflow-adapters'
import { apiClient } from '../../../../lib/api'
import { useAuthStore } from '../../../auth/authStore'
import { adaptReeveBlockType } from '../library/blockTypeAdapter'
import { createReferenceableId } from '../library/upstreamOutputs'

export type { CanvasFrame, WorkflowEditorState } from '@reeve-iot/workflow-core'
export { WORKFLOW_INPUT_NODE_ID, WORKFLOW_OUTPUT_NODE_ID, WorkflowEditorStoreContext }

function createReeveStore(options: Omit<WorkflowEditorStoreOptions, 'createId'>): WorkflowEditorStore {
  const store: WorkflowEditorStore = createLibraryStore({
    ...options,
    createId: () => createReferenceableId((id) => {
      const { nodes, edges } = store.getState()
      return nodes.some((n) => n.id === id) || edges.some((e) => e.id === id)
    }),
  })
  return store
}

let analysedWorkflowId: string | null = null

export function setAnalysedWorkflowId(id: string | null): void {
  analysedWorkflowId = id
}

const draftAnalysisClient: Parameters<typeof createDraftAnalysisSource>[0] = {
  analyzeDraft: ({ body }, init) =>
    apiClient.workflows.analyzeDraft(
      {
        workflowId: body.workflowId,
        revision: body.revision,
        definitionJson: body.definitionJson,
        inputParametersJson: body.inputParametersJson,
        outputParametersJson: body.outputParametersJson,
      },
      init?.signal,
    ),
}

const draftAnalysis = createDraftAnalysisSource(draftAnalysisClient, { workflowId: () => analysedWorkflowId })

const unownedDraftAnalysis = createDraftAnalysisSource(draftAnalysisClient)

const mayAnalyseDrafts = () => useAuthStore.getState().user?.permissions.includes('automations.manage') ?? false

export const createWorkflowEditorStore = (portTypes: PortTypeRegistry): WorkflowEditorStore =>
  createReeveStore({
    portTypes,
    adaptBlockType: adaptReeveBlockType,
    draftAnalysis: mayAnalyseDrafts() ? unownedDraftAnalysis : undefined,
  })

export interface WorkflowEditorSession {
  readonly portTypes: PortTypeRegistry
  readonly store: WorkflowEditorStore
}

let session: WorkflowEditorSession | null = null

export function openWorkflowEditorSession(portTypes: PortTypeRegistry): WorkflowEditorSession {
  session ??= {
    portTypes,
    store: createReeveStore({ portTypes, adaptBlockType: adaptReeveBlockType, draftAnalysis }),
  }
  return session
}

export function currentWorkflowEditorSession(): WorkflowEditorSession {
  if (session === null) throw new Error('The workflow editor was used before its port-type vocabulary was read.')
  return session
}

export function resetWorkflowEditorStore(): void {
  session = null
}

export function useEditorPortTypes(): PortTypeRegistry {
  return useContext(PortTypeRegistryContext) ?? currentWorkflowEditorSession().portTypes
}

const identitySelector = (state: WorkflowEditorState) => state

function useWorkflowEditorStoreInternal<T = WorkflowEditorState>(selector?: (state: WorkflowEditorState) => T): T {
  const store = useContext(WorkflowEditorStoreContext) ?? currentWorkflowEditorSession().store
  const effectiveSelector = selector ?? (identitySelector as (state: WorkflowEditorState) => T)
  return useStore(store, effectiveSelector)
}

type SetState = WorkflowEditorStore['setState']

const setState = ((partial: Parameters<SetState>[0], replace?: boolean) => {
  const adapted =
    typeof partial === 'object' && partial !== null && 'blockTypes' in partial && partial.blockTypes
      ? { ...partial, blockTypes: partial.blockTypes.map(adaptReeveBlockType) }
      : partial
  ;(currentWorkflowEditorSession().store.setState as (p: unknown, r?: boolean) => void)(adapted, replace)
}) as SetState

const getState: WorkflowEditorStore['getState'] = () => currentWorkflowEditorSession().store.getState()
const subscribe: WorkflowEditorStore['subscribe'] = (listener) => currentWorkflowEditorSession().store.subscribe(listener)

export const useWorkflowEditorStore = Object.assign(useWorkflowEditorStoreInternal, { getState, setState, subscribe })

export interface WorkflowEditorFindings {
  readonly structure: ValidationFinding[]
  readonly errors: ValidationFinding[]
  readonly warnings: ValidationFinding[]
}

function sameNodeApartFromPosition(a: WorkflowNode, b: WorkflowNode): boolean {
  if (a === b) return true
  const fieldsOfA = a as unknown as Record<string, unknown>
  const fieldsOfB = b as unknown as Record<string, unknown>
  const keysOfA = Object.keys(fieldsOfA)
  return keysOfA.length === Object.keys(fieldsOfB).length
    && keysOfA.every((key) => key === 'position' || (key in fieldsOfB && fieldsOfA[key] === fieldsOfB[key]))
}

export function sameNodesApartFromPositions(a: readonly WorkflowNode[], b: readonly WorkflowNode[]): boolean {
  return a === b || (a.length === b.length && a.every((node, i) => sameNodeApartFromPosition(node, b[i])))
}

const gradesAlike = (a: WorkflowEditorState, b: WorkflowEditorState): boolean =>
  sameNodesApartFromPositions(a.nodes, b.nodes)
  && a.edges === b.edges
  && a.canvasStack === b.canvasStack
  && a.blockTypes === b.blockTypes
  && a.workflowInputParams === b.workflowInputParams
  && a.workflowOutputParams === b.workflowOutputParams
  && a.loadedDocumentFault === b.loadedDocumentFault
  && a.portTypes === b.portTypes
  && a.validateStructureFindings === b.validateStructureFindings
  && a.validateWorkflowFindings === b.validateWorkflowFindings
  && a.validateWorkflowWarningFindings === b.validateWorkflowWarningFindings

function selectFindingsOnChange(): (state: WorkflowEditorState) => WorkflowEditorFindings {
  let graded: { state: WorkflowEditorState; findings: WorkflowEditorFindings } | null = null
  return (state) => {
    if (graded === null || !gradesAlike(graded.state, state)) {
      graded = {
        state,
        findings: {
          structure: state.validateStructureFindings(),
          errors: state.validateWorkflowFindings(),
          warnings: state.validateWorkflowWarningFindings(),
        },
      }
    }
    return graded.findings
  }
}

export function useWorkflowEditorFindings(): WorkflowEditorFindings {
  const [select] = useState(selectFindingsOnChange)
  return useWorkflowEditorStore(select)
}

function selectNodesOnChangeApartFromPositions(): (state: WorkflowEditorState) => WorkflowNode[] {
  let kept: WorkflowNode[] | null = null
  return (state) => {
    if (kept === null || !sameNodesApartFromPositions(kept, state.nodes)) kept = state.nodes
    return kept
  }
}

export function useNodesIgnoringPositions(): WorkflowNode[] {
  const [select] = useState(selectNodesOnChangeApartFromPositions)
  return useWorkflowEditorStore(select)
}
