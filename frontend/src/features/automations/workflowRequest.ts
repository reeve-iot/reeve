import type { ConcurrencySectionValue } from './workflow-editor/ConcurrencySection'
import type { WorkflowSaveRefusal } from './workflowSaveAnswer'

export interface WorkflowDocument extends WorkflowSettings {
  definition: string
}

export interface WorkflowSettings {
  inputs: string
  outputs: string
  name: string
  description: string | null
  folderId: string | null
  concurrency: ConcurrencySectionValue
  executionTimeoutSeconds: number | null
  retryPolicyJson: string | null
  checkpointPolicyJson: string | null
}

export interface WorkflowSaveBody extends WorkflowDocument {
  changeMessage: string | null
  autoPublish: boolean
}

export type WorkflowRequest =
  | { door: 'update'; body: WorkflowSaveBody }
  | { door: 'publish'; workflowId: string }
  | { door: 'rollback'; workflowId: string; versionNumber: number }

export type WorkflowCreation = { door: 'create' } | { door: 'import' }

export function requestToRepeat(sent: WorkflowRequest | WorkflowCreation, refusal: WorkflowSaveRefusal): WorkflowRequest | null {
  const creates = sent.door === 'create' || sent.door === 'import'
  switch (refusal.kind) {
    case 'publishOwed':
      return creates ? { door: 'publish', workflowId: refusal.stored.workflow.id } : sent
    case 'compileUnanswered':
      return creates ? null : sent
    case 'changedByAnotherWrite':
    case 'doesNotCompile':
    case 'refused':
      return null
  }
}

export function sameDocument(a: WorkflowDocument, b: WorkflowDocument): boolean {
  return a.definition === b.definition && sameSettings(a, b)
}

export function sameSettings(a: WorkflowSettings, b: WorkflowSettings): boolean {
  return a.inputs === b.inputs
    && a.outputs === b.outputs
    && a.name === b.name
    && a.description === b.description
    && a.folderId === b.folderId
    && a.concurrency.mode === b.concurrency.mode
    && a.concurrency.maxConcurrentRuns === b.concurrency.maxConcurrentRuns
    && a.concurrency.maxQueuedRuns === b.concurrency.maxQueuedRuns
    && a.concurrency.overflowBehavior === b.concurrency.overflowBehavior
    && a.executionTimeoutSeconds === b.executionTimeoutSeconds
    && a.retryPolicyJson === b.retryPolicyJson
    && a.checkpointPolicyJson === b.checkpointPolicyJson
}
