import { describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { server } from '../test/server'
import { apiClient } from './api'

const enabledId = '11111111-1111-1111-1111-111111111111'
const disabledId = '22222222-2222-2222-2222-222222222222'

function backendSummary(id: string, name: string) {
  return {
    id,
    name,
    description: null,
    hostMetadata: null,
    hasImportWarnings: false,
    revision: 3,
    importWarningsJson: null,
    hasInputParameters: false,
    hasOutputParameters: false,
    updatedAtUtc: '2026-11-14T03:00:00.1234567+00:00',
    lastExecutedAtUtc: null,
    executionCount: 0,
    lastExecutionStatus: null,
    hasUnpublishedChanges: true,
    currentVersionNumber: null,
  }
}

describe('apiClient.workflows.list', () => {
  it('parses summaries the backend sends without isEnabled and derives it from the enabled states', async () => {
    server.use(
      http.get('/api/workflows', () =>
        HttpResponse.json([backendSummary(enabledId, 'On'), backendSummary(disabledId, 'Off')]),
      ),
      http.get('/api/workflows/enabled', () => HttpResponse.json({ disabledWorkflowIds: [disabledId] })),
    )

    const workflows = await apiClient.workflows.list()

    expect(workflows.map((w) => [w.name, w.isEnabled])).toEqual([
      ['On', true],
      ['Off', false],
    ])
  })
})

describe('apiClient.workflows.scriptHolders', () => {
  it('reads the ids of the workflows that hold a C# script block', async () => {
    server.use(http.get('/api/workflows/script-holders', () => HttpResponse.json({ publishedHolderIds: [enabledId], draftHolderIds: [disabledId] })))

    expect(await apiClient.workflows.scriptHolders()).toEqual({ publishedHolderIds: [enabledId], draftHolderIds: [disabledId] })
  })
})
