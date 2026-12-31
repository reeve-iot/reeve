import { z } from 'zod'
import {
  automationResponseSchema as automationResponseWireSchema,
  automationSummaryResponseSchema as automationSummaryResponseWireSchema,
  bundleBulkImportResultSchema as bundleBulkImportResultWireSchema,
  bundleExportSchema as bundleExportWireSchema,
  compilationDiagnosticResponseSchema,
  createWorkflowResponseSchema as createWorkflowResponseWireSchema,
  importedWorkflowPublicationSchema as importedWorkflowPublicationWireSchema,
  pagedWorkflowExecutionsResponseSchema as pagedWorkflowExecutionsResponseWireSchema,
  sceneExportSchema as sceneExportWireSchema,
  updateWorkflowResponseSchema as updateWorkflowResponseWireSchema,
  workflowExecutionDetailResponseSchema as workflowExecutionDetailResponseWireSchema,
  workflowExecutionLogEntryResponseSchema as workflowExecutionLogEntryResponseWireSchema,
  workflowExecutionResponseSchema as workflowExecutionResponseWireSchema,
  workflowExecutionStateDetailResponseSchema as workflowExecutionStateDetailResponseWireSchema,
  workflowExecutionStepResponseSchema as workflowExecutionStepResponseWireSchema,
  workflowExecutionSummaryResponseSchema as workflowExecutionSummaryResponseWireSchema,
  workflowExportSchema as workflowExportWireSchema,
  workflowResponseSchema as workflowResponseWireSchema,
  type WorkflowSaveOutcome,
  workflowSummaryResponseSchema as workflowSummaryResponseWireSchema,
} from './generated/automations'

export { dependentResponseSchema } from './generated/automations'

export type WorkflowHostMetadata = Record<string, string> | null

export const WORKFLOW_FOLDER_KEY = 'folderId'

export function folderIdOfMetadata(hostMetadata: WorkflowHostMetadata | undefined): string | null {
  return hostMetadata?.[WORKFLOW_FOLDER_KEY] ?? null
}

export function folderMetadataOf(folderId: string | null | undefined): Record<string, string> | null {
  return folderId ? { [WORKFLOW_FOLDER_KEY]: folderId } : null
}

export const workflowSummaryResponseSchema = workflowSummaryResponseWireSchema.extend({
  isEnabled: z.boolean(),
})
export type WorkflowSummaryResponse = z.infer<typeof workflowSummaryResponseSchema>

export const workflowModeSchema = z.enum(['Single', 'Restart', 'Queued', 'Parallel'])
export type WorkflowMode = z.infer<typeof workflowModeSchema>
export const workflowOverflowBehaviorSchema = z.enum(['Drop', 'Log', 'Error'])
export type WorkflowOverflowBehavior = z.infer<typeof workflowOverflowBehaviorSchema>

export const workflowResponseSchema = workflowResponseWireSchema.extend({
  mode: workflowModeSchema.default('Single'),
  maxConcurrentRuns: z.number().int().min(1).default(1),
  maxQueuedRuns: z.number().int().min(0).default(10),
  overflowBehavior: workflowOverflowBehaviorSchema.default('Drop'),
})
export type WorkflowResponse = z.infer<typeof workflowResponseSchema>

export const triggerMatchModeSchema = z.enum(['Any', 'All'])
export type TriggerMatchMode = z.infer<typeof triggerMatchModeSchema>

export const automationSummaryResponseSchema = automationSummaryResponseWireSchema.extend({
  triggerMatchMode: triggerMatchModeSchema.default('Any'),
})
export type AutomationSummaryResponse = z.infer<typeof automationSummaryResponseSchema>

export const automationResponseSchema = automationResponseWireSchema.extend({
  triggerMatchMode: triggerMatchModeSchema.default('Any'),
})
export type AutomationResponse = z.infer<typeof automationResponseSchema>

export const workflowExecutionStatusSchema = z.enum(['Running', 'Succeeded', 'Failed', 'Cancelled', 'TimedOut'])
export type WorkflowExecutionStatus = z.infer<typeof workflowExecutionStatusSchema>
export const workflowExecutionStepStatusSchema = z.enum(['Succeeded', 'Failed', 'Skipped'])
export type WorkflowExecutionStepStatus = z.infer<typeof workflowExecutionStepStatusSchema>
export const executionFailureReasonSchema = z.enum([
  'did-not-compile', 'compilation-unanswered', 'start-arguments-invalid', 'node-validation-refused', 'cancelled-by-upgrade',
])
export type ExecutionFailureReason = z.infer<typeof executionFailureReasonSchema>

export const workflowExecutionResponseSchema = workflowExecutionResponseWireSchema.extend({
  status: workflowExecutionStatusSchema,
  failureReason: executionFailureReasonSchema.nullable(),
})
export type WorkflowExecutionResponse = z.infer<typeof workflowExecutionResponseSchema>

export const pagedWorkflowExecutionsResponseSchema = pagedWorkflowExecutionsResponseWireSchema.extend({
  items: z.array(workflowExecutionResponseSchema),
  totalCount: z.number().int().nonnegative(),
  skip: z.number().int().nonnegative(),
  take: z.number().int().positive(),
})
export type PagedWorkflowExecutionsResponse = z.infer<typeof pagedWorkflowExecutionsResponseSchema>

export const workflowExecutionStepResponseSchema = workflowExecutionStepResponseWireSchema.extend({
  status: workflowExecutionStepStatusSchema,
  attemptNumber: z.number().int().optional(),
  callStackJson: z.string().nullable().optional(),
})
export type WorkflowExecutionStepResponse = z.infer<typeof workflowExecutionStepResponseSchema>

export const workflowExecutionLogEntryResponseSchema = workflowExecutionLogEntryResponseWireSchema.extend({
  attemptNumber: z.number().int().optional(),
})
export type WorkflowExecutionLogEntryResponse = z.infer<typeof workflowExecutionLogEntryResponseSchema>

export const workflowExecutionDetailResponseSchema = workflowExecutionDetailResponseWireSchema.extend({
  status: workflowExecutionStatusSchema,
  entries: z.array(workflowExecutionLogEntryResponseSchema),
  steps: z.array(workflowExecutionStepResponseSchema).default([]),
  failureReason: executionFailureReasonSchema.nullable(),
  grantedAtUtc: z.iso.datetime({ offset: true }).nullable().optional(),
})
export type WorkflowExecutionDetailResponse = z.infer<typeof workflowExecutionDetailResponseSchema>

export const workflowExecutionStateStatusSchema = z.enum([
  'Pending',
  'Running',
  'Sleeping',
  'Suspended',
  'Waiting',
  'Completed',
  'Failed',
  'Cancelled',
])
export type WorkflowExecutionStateStatus = z.infer<typeof workflowExecutionStateStatusSchema>

export const workflowExecutionSummaryResponseSchema = workflowExecutionSummaryResponseWireSchema.extend({
  status: workflowExecutionStateStatusSchema,
})
export type WorkflowExecutionSummaryResponse = z.infer<typeof workflowExecutionSummaryResponseSchema>

export const workflowExecutionStateDetailResponseSchema = workflowExecutionStateDetailResponseWireSchema.extend({
  status: workflowExecutionStateStatusSchema,
})
export type WorkflowExecutionStateDetailResponse = z.infer<typeof workflowExecutionStateDetailResponseSchema>

interface WorkflowSaveAnswerMembers {
  outcome: WorkflowSaveOutcome
  versionId: string | null
  versionNumber: number | null
  diagnostics: readonly unknown[]
  versionPublished: boolean
  publishDeferred: boolean
}

export function refuseDisagreeingSaveMembers(answer: WorkflowSaveAnswerMembers, ctx: z.RefinementCtx): void {
  const disagreements: string[] = []
  const wroteNoText = answer.outcome === 'Unchanged' || answer.outcome === 'DraftUnchanged'
  if (answer.versionPublished !== (answer.outcome === 'Published')) disagreements.push('versionPublished')
  if (answer.publishDeferred !== (answer.outcome === 'PublishDeferred')) disagreements.push('publishDeferred')
  if ((answer.diagnostics.length > 0) !== (answer.outcome === 'DraftDoesNotCompile')) disagreements.push('diagnostics')
  if ((answer.versionId === null) !== wroteNoText) disagreements.push('versionId')
  if ((answer.versionNumber === null) !== (answer.versionId === null)) disagreements.push('versionNumber')
  for (const member of disagreements) {
    ctx.addIssue({ code: 'custom', path: [member], message: `${member} disagrees with outcome '${answer.outcome}'` })
  }
}

export const updateWorkflowResponseSchema = updateWorkflowResponseWireSchema.extend({
  workflow: workflowResponseSchema,
}).superRefine(refuseDisagreeingSaveMembers)
export type UpdateWorkflowResponse = z.infer<typeof updateWorkflowResponseSchema>

export const createWorkflowResponseSchema = createWorkflowResponseWireSchema.extend({
  workflow: workflowResponseSchema,
}).superRefine(refuseDisagreeingSaveMembers)
export type CreateWorkflowResponse = z.infer<typeof createWorkflowResponseSchema>

export const workflowSaveNotPublishedProblemSchema = createWorkflowResponseWireSchema.extend({
  status: z.literal(503),
  detail: z.string(),
  workflow: workflowResponseSchema,
  outcome: z.literal('PublishDeferred'),
}).superRefine(refuseDisagreeingSaveMembers)
export type WorkflowSaveNotPublishedProblem = z.infer<typeof workflowSaveNotPublishedProblemSchema>

export const compilationProblemSchema = z.object({
  status: z.literal(400),
  detail: z.string(),
  diagnostics: z.array(compilationDiagnosticResponseSchema),
})
export type CompilationProblem = z.infer<typeof compilationProblemSchema>

export const importedWorkflowPublicationSchema = importedWorkflowPublicationWireSchema.superRefine(refuseDisagreeingSaveMembers)
export type ImportedWorkflowPublication = z.infer<typeof importedWorkflowPublicationSchema>

export const bundleBulkImportResultSchema = bundleBulkImportResultWireSchema.extend({
  workflows: z.array(importedWorkflowPublicationSchema),
})
export type BundleBulkImportResult = z.infer<typeof bundleBulkImportResultSchema>

export const workflowExportSchema = workflowExportWireSchema.extend({
  name: z.string().min(1),
  definitionJson: z.string().min(1),
})
export type WorkflowExport = z.infer<typeof workflowExportSchema>

export const sceneExportSchema = sceneExportWireSchema.extend({
  name: z.string().min(1),
})
export type SceneExport = z.infer<typeof sceneExportSchema>

export const bundleExportSchema = bundleExportWireSchema.extend({
  workflows: z.record(z.string(), workflowExportSchema),
  scenes: z.record(z.string(), sceneExportSchema),
})
export type BundleExport = z.infer<typeof bundleExportSchema>
