import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it } from 'vitest'
import { setupUser } from '../../../test/userEvent'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { ActiveRunsPanel } from './ActiveRunsPanel'

const WORKFLOW_ID = '7c1f0d7e-0000-4000-8000-000000000001'
const RUN_ID = '7c1f0d7e-0000-4000-8000-0000000000aa'

const waitingRun = {
  executionId: RUN_ID,
  workflowId: WORKFLOW_ID,
  workflowVersion: 1,
  status: 'Waiting',
  currentBlockPath: 'wait',
  triggerSource: 'manual',
  startedAtUtc: '2026-11-19T10:00:00Z',
  completedAtUtc: null,
  lastTransitionUtc: '2026-11-19T10:00:01Z',
  waitUntilUtc: null,
  waitForEventKey: 'door.opened',
  failureReason: null,
}

afterEach(() => queryClient.clear())

describe('ActiveRunsPanel', () => {
  it('cancels a run of the workflow through the workflow, and drops it once it has ended', async () => {
    let live = [waitingRun]
    const cancelled: string[] = []
    server.use(
      http.get(`/api/workflows/${WORKFLOW_ID}/active-runs`, () => HttpResponse.json({ runs: live, moreRunning: false })),
      http.post(`/api/workflows/${WORKFLOW_ID}/active-runs/:executionId/cancel`, ({ params }) => {
        cancelled.push(String(params.executionId))
        live = []
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const user = setupUser()
    render(<ActiveRunsPanel workflowId={WORKFLOW_ID} />)

    const region = await screen.findByRole('region', { name: 'Runs in progress' })
    expect(within(region).getByText('Running')).toBeInTheDocument()
    expect(within(region).getByText(/^Waiting · Started/)).toBeInTheDocument()
    await user.click(within(region).getByRole('button', { name: /^Cancel the run started/ }))

    await waitFor(() => expect(screen.queryByRole('region', { name: 'Runs in progress' })).not.toBeInTheDocument())
    expect(cancelled).toEqual([RUN_ID])
  })

  it('calls a parked run Running, as the history table does, and says it is waiting', async () => {
    server.use(
      http.get(`/api/workflows/${WORKFLOW_ID}/active-runs`, () =>
        HttpResponse.json({ runs: [{ ...waitingRun, status: 'Suspended' }], moreRunning: false })),
    )
    render(<ActiveRunsPanel workflowId={WORKFLOW_ID} />)

    const region = await screen.findByRole('region', { name: 'Runs in progress' })
    expect(within(region).getByText('Running')).toBeInTheDocument()
    expect(within(region).getByText(/^Waiting · Started/)).toBeInTheDocument()
    expect(within(region).queryByText('Suspended')).not.toBeInTheDocument()
  })

  it('says a run that has not started yet is queued', async () => {
    server.use(
      http.get(`/api/workflows/${WORKFLOW_ID}/active-runs`, () =>
        HttpResponse.json({ runs: [{ ...waitingRun, status: 'Pending' }], moreRunning: false })),
    )
    render(<ActiveRunsPanel workflowId={WORKFLOW_ID} />)

    const region = await screen.findByRole('region', { name: 'Runs in progress' })
    expect(within(region).getByText(/^Queued · Started/)).toBeInTheDocument()
  })

  it('says when more runs are in progress than are listed', async () => {
    server.use(
      http.get(`/api/workflows/${WORKFLOW_ID}/active-runs`, () => HttpResponse.json({ runs: [waitingRun], moreRunning: true })),
    )
    render(<ActiveRunsPanel workflowId={WORKFLOW_ID} />)

    expect(await screen.findByText(/Only the 1 newest runs are listed; more are running/)).toBeInTheDocument()
  })

  it('says why a run could not be cancelled, and reads the list again', async () => {
    let reads = 0
    server.use(
      http.get(`/api/workflows/${WORKFLOW_ID}/active-runs`, () => {
        reads += 1
        return HttpResponse.json({ runs: [waitingRun], moreRunning: false })
      }),
      http.post(`/api/workflows/${WORKFLOW_ID}/active-runs/:executionId/cancel`, () =>
        HttpResponse.json(
          { title: 'Conflict', detail: "Execution is already in terminal status 'Completed' and cannot be cancelled.", status: 409 },
          { status: 409 },
        )),
    )
    const user = setupUser()
    render(<ActiveRunsPanel workflowId={WORKFLOW_ID} />)

    await user.click(await screen.findByRole('button', { name: /^Cancel the run started/ }))

    expect(await screen.findByText(/already in terminal status 'Completed'/)).toBeInTheDocument()
    await waitFor(() => expect(reads).toBe(2))
  })
})
