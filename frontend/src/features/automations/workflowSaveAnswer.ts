import { ApiError, WriteRefusedError, WriteUnconfirmedError, isAdmissionRefusal } from '../../lib/http'
import {
  compilationProblemSchema,
  type WorkflowSaveNotPublishedProblem,
  workflowSaveNotPublishedProblemSchema,
} from '../../contracts/automationContracts'
import type { CompilationDiagnosticResponse, WorkflowSaveOutcome } from '../../contracts/generated/automations'

export type WorkflowSaveRefusal =
  | { kind: 'publishOwed'; detail: string; stored: WorkflowSaveNotPublishedProblem; retryAfterSeconds: number | null }
  | { kind: 'compileUnanswered'; detail: string; retryAfterSeconds: number | null }
  | { kind: 'changedByAnotherWrite'; detail: string }
  | { kind: 'doesNotCompile'; detail: string; diagnostics: CompilationDiagnosticResponse[] }
  | { kind: 'refused'; status: number | null; detail: string }

export function readWorkflowSaveRefusal(error: unknown): WorkflowSaveRefusal {
  if (!(error instanceof ApiError)) {
    return { kind: 'refused', status: null, detail: error instanceof Error ? error.message : String(error) }
  }
  if (error instanceof WriteRefusedError || error instanceof WriteUnconfirmedError || isAdmissionRefusal(error)) {
    return { kind: 'refused', status: error.status ?? null, detail: error.message }
  }
  const retryAfterSeconds = error.retryAfterSeconds ?? null
  switch (error.status) {
    case 503: {
      const stored = workflowSaveNotPublishedProblemSchema.safeParse(error.data)
      return stored.success
        ? { kind: 'publishOwed', detail: stored.data.detail, stored: stored.data, retryAfterSeconds }
        : { kind: 'compileUnanswered', detail: error.message, retryAfterSeconds }
    }
    case 409:
      return { kind: 'changedByAnotherWrite', detail: error.message }
    case 400: {
      const problem = compilationProblemSchema.safeParse(error.data)
      return problem.success
        ? { kind: 'doesNotCompile', detail: problem.data.detail, diagnostics: problem.data.diagnostics }
        : { kind: 'refused', status: 400, detail: error.message }
    }
    default:
      return { kind: 'refused', status: error.status ?? null, detail: error.message }
  }
}

export interface WorkflowSaveOutcomeReading {
  published: boolean
  markers: 'set' | 'clear' | 'keep'
  offersPublish: boolean
  summary: string
}

export function readWorkflowSaveOutcome(outcome: WorkflowSaveOutcome, versionNumber: number | null): WorkflowSaveOutcomeReading {
  const version = versionNumber === null ? 'the draft' : `draft v${versionNumber}`
  switch (outcome) {
    case 'Published':
      return { published: true, markers: 'clear', offersPublish: false, summary: `Published as v${versionNumber ?? '?'}.` }
    case 'Unchanged':
      return { published: false, markers: 'keep', offersPublish: false, summary: 'Nothing changed in the workflow text: there was nothing to publish.' }
    case 'DraftDoesNotCompile':
      return { published: false, markers: 'set', offersPublish: false, summary: `Saved as ${version}, not published: it does not compile.` }
    case 'DraftCompiles':
      return { published: false, markers: 'clear', offersPublish: true, summary: `Saved as ${version}, not published. It compiles; publish it to make automations run it.` }
    case 'DraftNotJudged':
      return { published: false, markers: 'keep', offersPublish: true, summary: `Saved as ${version}, not published. Whether it compiles was not checked.` }
    case 'DraftUnchanged':
      return {
        published: false,
        markers: 'keep',
        offersPublish: true,
        summary: 'No new version: the workflow text is the standing draft\'s, still not published. Its name, folder and settings were saved.',
      }
    case 'PublishDeferred':
      return { published: false, markers: 'keep', offersPublish: true, summary: `Saved as ${version}, not published: publishing it could not be finished yet.` }
  }
}
