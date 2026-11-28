import { describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import type { JsonBodyType } from 'msw'
import { server } from '../../test/server'
import { apiClient } from '../../lib/api'
import { readRetryAfterSeconds } from '../../lib/http'
import { readWorkflowSaveOutcome, readWorkflowSaveRefusal } from './workflowSaveAnswer'
import { requestToRepeat } from './workflowRequest'
import type { UpdateWorkflowRequest, WorkflowSaveOutcome } from '../../contracts/generated/automations'

const WF_ID = '6b1a0000-0000-4000-8000-000000000001'
const VERSION_ID = '9c4a0000-0000-4000-8000-000000000002'

const workflow = {
  id: WF_ID,
  name: 'B',
  description: null,
  hostMetadata: null,
  definitionJson: '{"nodes":[],"edges":[]}',
  inputParametersJson: '[]',
  outputParametersJson: '[]',
  isEnabled: true,
  hasImportWarnings: false,
  importWarningsJson: null,
  createdByUserId: '11111111-0000-4000-8000-000000000001',
  createdAtUtc: '2026-09-28T10:00:00Z',
  updatedAtUtc: '2026-09-28T10:00:00Z',
  currentVersionId: null,
  draftVersionId: VERSION_ID,
  currentVersionNumber: null,
  draftVersionNumber: 2,
  revision: 3,
}

const diagnostic = {
  ruleId: 'block-type-unknown',
  message: "Block type 'NoSuchBlock' is not registered.",
  nodeId: 'n1',
  portName: null,
  canvasPath: [],
  blockSource: null,
}

const request: UpdateWorkflowRequest = { name: 'B', definitionJson: '{"nodes":[],"edges":[]}', autoPublish: true }

function answering(status: number, body: JsonBodyType, headers: Record<string, string> = {}) {
  server.use(http.put(`*/api/workflows/${WF_ID}`, () => HttpResponse.json(body, { status, headers })))
}

describe('the update door, status by status', () => {
  it('200 published: the outcome says so and the version is the current one', async () => {
    answering(200, {
      workflow: { ...workflow, currentVersionId: VERSION_ID, draftVersionId: null },
      cascade: null,
      outcome: 'Published',
      versionId: VERSION_ID,
      versionNumber: 2,
      diagnostics: [],
      versionPublished: true,
      publishDeferred: false,
    })

    const answer = await apiClient.workflows.update(WF_ID, request)

    expect(answer.outcome).toBe('Published')
    expect(readWorkflowSaveOutcome(answer.outcome, answer.versionNumber).published).toBe(true)
  })

  it('200 draft with diagnostics: stored as the draft, not published, the diagnostics become the markers', async () => {
    answering(200, {
      workflow,
      cascade: null,
      outcome: 'DraftDoesNotCompile',
      versionId: VERSION_ID,
      versionNumber: 2,
      diagnostics: [diagnostic],
      versionPublished: false,
      publishDeferred: false,
    })

    const answer = await apiClient.workflows.update(WF_ID, request)
    const reading = readWorkflowSaveOutcome(answer.outcome, answer.versionNumber)

    expect(answer.diagnostics).toEqual([diagnostic])
    expect(reading.published).toBe(false)
    expect(reading.markers).toBe('set')
    expect(reading.summary).toMatch(/draft v2, not published/)
  })

  it('400 with diagnostics: the refusal carries them beside the detail', async () => {
    const detail = 'The workflow does not compile: 1 problem(s), the first is block-type-unknown: …'
    answering(400, { title: 'Bad Request', status: 400, detail, instance: '/x', traceId: 't', diagnostics: [diagnostic] })

    const refusal = readWorkflowSaveRefusal(await apiClient.workflows.update(WF_ID, request).catch((e: unknown) => e))

    expect(refusal).toEqual({ kind: 'doesNotCompile', detail, diagnostics: [diagnostic] })
  })

  it('400 of an unreadable text: the detail names the rule, and nothing claims a verdict', async () => {
    const detail = 'The workflow is invalid: the definition has no nodes array.'
    answering(400, { title: 'Bad Request', status: 400, detail, instance: '/x', traceId: 't' })

    const refusal = readWorkflowSaveRefusal(await apiClient.workflows.update(WF_ID, request).catch((e: unknown) => e))

    expect(refusal).toEqual({ kind: 'refused', status: 400, detail })
  })

  it('409: changed by another write, which the editor answers by reading the workflow again', async () => {
    const detail = `Workflow '${WF_ID}' was changed by another write after this one read it; nothing was published. Read it again and retry.`
    answering(409, { title: 'Conflict', status: 409, detail, instance: '/x', traceId: 't' })

    const refusal = readWorkflowSaveRefusal(await apiClient.workflows.update(WF_ID, request).catch((e: unknown) => e))

    expect(refusal).toEqual({ kind: 'changedByAnotherWrite', detail })
  })

  it('503 with Retry-After: the stored draft and the delay before the save is sent again', async () => {
    const detail = `The save is stored as the draft of workflow '${WF_ID}', and publishing it could not be finished. Publish the draft again later.`
    answering(503, {
      title: 'Service Unavailable', status: 503, detail, instance: '/x', traceId: 't',
      workflow, outcome: 'PublishDeferred', versionId: VERSION_ID, versionNumber: 2,
      diagnostics: [], versionPublished: false, publishDeferred: true, droppedSecrets: [],
    }, { 'Retry-After': '5' })

    const refusal = readWorkflowSaveRefusal(await apiClient.workflows.update(WF_ID, request).catch((e: unknown) => e))

    expect(refusal.kind).toBe('publishOwed')
    if (refusal.kind !== 'publishOwed') return
    expect(refusal.retryAfterSeconds).toBe(5)
    expect(refusal.stored.versionId).toBe(VERSION_ID)
    expect(refusal.detail).toBe(detail)
  })

  it('503 that carries no save (compile unanswered) is told apart from a stored one', async () => {
    const detail = 'Whether the workflow compiles could not be answered; nothing was done. Try again later.'
    answering(503, { title: 'Service Unavailable', status: 503, detail }, { 'Retry-After': '5' })

    const refusal = readWorkflowSaveRefusal(await apiClient.workflows.update(WF_ID, request).catch((e: unknown) => e))

    expect(refusal).toEqual({ kind: 'compileUnanswered', detail, retryAfterSeconds: 5 })
  })
})

describe('readWorkflowSaveRefusal — a cluster answer asks for no resend', () => {
  it.each([
    ['write_refused', 503],
    ['write_unconfirmed', 202],
    ['replica_behind', 503],
  ])('%s is a refusal that repeats nothing, even with a Retry-After', async (errorCode, status) => {
    answering(status, { title: 'Cluster', status, errorCode }, { 'Retry-After': '1' })

    const refusal = readWorkflowSaveRefusal(await apiClient.workflows.update(WF_ID, request).catch((e: unknown) => e))

    expect(refusal.kind).toBe('refused')
    expect(requestToRepeat({ door: 'update', body: request as never }, refusal)).toBeNull()
  })
})

describe('readWorkflowSaveOutcome', () => {
  const outcomes: WorkflowSaveOutcome[] = [
    'Unchanged', 'DraftUnchanged', 'Published', 'DraftDoesNotCompile', 'DraftCompiles', 'DraftNotJudged', 'PublishDeferred',
  ]

  it('gives no two outcomes the same words', () => {
    const summaries = outcomes.map((o) => readWorkflowSaveOutcome(o, 3).summary)
    expect(new Set(summaries).size).toBe(outcomes.length)
  })

  it('never calls an unchanged save or a publish "not published"', () => {
    expect(readWorkflowSaveOutcome('Unchanged', null).summary).not.toMatch(/not published/)
    expect(readWorkflowSaveOutcome('Published', 3).summary).not.toMatch(/not published/)
  })

  it('clears the markers only on a publish or a compiling draft, and sets them only from a draft that does not compile', () => {
    const markers = Object.fromEntries(outcomes.map((o) => [o, readWorkflowSaveOutcome(o, 3).markers]))
    expect(markers).toEqual({
      Unchanged: 'keep', DraftUnchanged: 'keep', Published: 'clear', DraftDoesNotCompile: 'set',
      DraftCompiles: 'clear', DraftNotJudged: 'keep', PublishDeferred: 'keep',
    })
  })

  it('never offers Publish where nothing stands to publish or where the draft is known not to compile', () => {
    expect(readWorkflowSaveOutcome('Unchanged', null).offersPublish).toBe(false)
    expect(readWorkflowSaveOutcome('Published', 3).offersPublish).toBe(false)
    expect(readWorkflowSaveOutcome('DraftDoesNotCompile', 3).offersPublish).toBe(false)
  })

  it('offers Publish wherever a draft stands that may publish', () => {
    const offers = Object.fromEntries(outcomes.map((o) => [o, readWorkflowSaveOutcome(o, 3).offersPublish]))
    expect(offers).toEqual({
      Unchanged: false, DraftUnchanged: true, Published: false, DraftDoesNotCompile: false,
      DraftCompiles: true, DraftNotJudged: true, PublishDeferred: true,
    })
  })

  it('says a draft-unchanged save kept the text and saved the rest: a rename is never "nothing new to save"', () => {
    const summary = readWorkflowSaveOutcome('DraftUnchanged', null).summary
    expect(summary).toMatch(/text is the standing draft's/)
    expect(summary).toMatch(/name, folder and settings were saved/)
    expect(summary).not.toMatch(/Nothing new to save/)
  })
})

describe('readRetryAfterSeconds', () => {
  it('reads delta-seconds and an HTTP date, and nothing else', () => {
    const now = Date.parse('2026-09-28T10:00:00Z')
    expect(readRetryAfterSeconds('5', now)).toBe(5)
    expect(readRetryAfterSeconds('Mon, 28 Sep 2026 10:00:07 GMT', now)).toBe(7)
    expect(readRetryAfterSeconds('Mon, 28 Sep 2026 09:59:00 GMT', now)).toBe(0)
    expect(readRetryAfterSeconds('-3', now)).toBeUndefined()
    expect(readRetryAfterSeconds('soon', now)).toBeUndefined()
    expect(readRetryAfterSeconds(undefined, now)).toBeUndefined()
  })
})
