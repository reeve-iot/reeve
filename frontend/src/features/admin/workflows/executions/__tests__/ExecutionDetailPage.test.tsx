import { act, screen } from '@testing-library/react'
import { setupUser } from '../../../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { beforeAll, describe, expect, it, vi } from 'vitest'
import { renderApp, warmUpRoute } from '../../../../../test/render'
import { server } from '../../../../../test/server'
import type { WorkflowExecutionStateDetailResponse } from '../../../../../contracts/automationContracts'

const TEST_EXECUTION_ID = 'e3e3e3e3-e3e3-4e3e-8e3e-e3e3e3e3e3e3'
const TEST_WORKFLOW_ID = 'a2a2a2a2-a2a2-4a2a-8a2a-a2a2a2a2a2a2'
const DETAIL_PATH = `/app/admin/workflows/executions/${TEST_EXECUTION_ID}`

const runningDetailFixture: WorkflowExecutionStateDetailResponse = {
  executionId: TEST_EXECUTION_ID,
  workflowId: TEST_WORKFLOW_ID,
  workflowVersion: 5,
  status: 'Running',
  currentBlockPath: 'root/SendNotification',
  triggerSource: 'StateChange',
  startedAtUtc: '2026-05-25T11:00:00Z',
  completedAtUtc: null,
  lastTransitionUtc: '2026-05-25T11:00:02Z',
  waitUntilUtc: null,
  waitForEventKey: null,
  failureReason: null,
  version: 2,
}

const completedDetailFixture: WorkflowExecutionStateDetailResponse = {
  executionId: TEST_EXECUTION_ID,
  workflowId: TEST_WORKFLOW_ID,
  workflowVersion: 5,
  status: 'Completed',
  currentBlockPath: '',
  triggerSource: null,
  startedAtUtc: '2026-05-25T10:00:00Z',
  completedAtUtc: '2026-05-25T10:00:08Z',
  lastTransitionUtc: '2026-05-25T10:00:08Z',
  waitUntilUtc: null,
  waitForEventKey: null,
  failureReason: null,
  version: 4,
}

const failedDetailFixture: WorkflowExecutionStateDetailResponse = {
  ...completedDetailFixture,
  status: 'Failed',
  failureReason: 'Timeout after 30 s',
  completedAtUtc: '2026-05-25T10:00:30Z',
  lastTransitionUtc: '2026-05-25T10:00:30Z',
}

beforeAll(async () => {
  server.use(
    http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () => HttpResponse.json(runningDetailFixture)),
  )
  await warmUpRoute({ path: DETAIL_PATH }, (wait) => screen.findByText(TEST_EXECUTION_ID, {}, wait))
})

describe('ExecutionDetailPage', () => {
  it('renders execution ID and workflow ID', async () => {
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json(runningDetailFixture),
      ),
    )
    await renderApp({ path: DETAIL_PATH })
    expect(await screen.findByText(TEST_EXECUTION_ID)).toBeInTheDocument()
    expect(screen.getByText(TEST_WORKFLOW_ID)).toBeInTheDocument()
  })

  it('shows the status chip for Running', async () => {
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json(runningDetailFixture),
      ),
    )
    await renderApp({ path: DETAIL_PATH })
    const chips = await screen.findAllByText('Running')
    expect(chips.length).toBeGreaterThanOrEqual(1)
  })

  it('shows the end of a suspended run without being opened again', async () => {
    let status: WorkflowExecutionStateDetailResponse['status'] = 'Suspended'
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json({ ...runningDetailFixture, status }),
      ),
    )
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    try {
      await renderApp({ path: DETAIL_PATH })
      expect((await screen.findAllByText('Suspended')).length).toBeGreaterThanOrEqual(1)

      status = 'Completed'
      await act(async () => { await vi.advanceTimersByTimeAsync(3_000) })

      expect(await screen.findByText(/terminal state/i)).toBeInTheDocument()
    } finally {
      vi.useRealTimers()
    }
  })

  it('shows row version', async () => {
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json(runningDetailFixture),
      ),
    )
    await renderApp({ path: DETAIL_PATH })
    expect(await screen.findByText(/row version: 2/i)).toBeInTheDocument()
  })

  it('shows Cancel button for non-terminal Running execution with home.manage permission', async () => {
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json(runningDetailFixture),
      ),
    )
    await renderApp({
      path: DETAIL_PATH,
      user: {
        id: 'u-admin',
        userName: 'admin',
        displayName: 'Admin User',
        email: 'admin@example.com',
        mustChangePassword: false,
        roles: ['Administrator'],
        permissions: ['audit.view', 'home.manage'],
      },
    })
    expect(await screen.findByRole('button', { name: /cancel execution/i })).toBeInTheDocument()
  })

  it('does NOT show Cancel button for terminal Completed execution', async () => {
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json(completedDetailFixture),
      ),
    )
    await renderApp({ path: DETAIL_PATH })
    const chips = await screen.findAllByText('Completed')
    expect(chips.length).toBeGreaterThanOrEqual(1)
    expect(screen.queryByRole('button', { name: /cancel execution/i })).not.toBeInTheDocument()
  })

  it('shows terminal state info alert for Completed execution', async () => {
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json(completedDetailFixture),
      ),
    )
    await renderApp({ path: DETAIL_PATH })
    expect(await screen.findByText(/terminal state/i)).toBeInTheDocument()
  })

  it('shows failure reason in the state timeline for Failed execution', async () => {
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json(failedDetailFixture),
      ),
    )
    await renderApp({ path: DETAIL_PATH })
    expect(await screen.findByText(/timeout after 30 s/i)).toBeInTheDocument()
  })

  it('does NOT show Cancel button for users without home.manage permission', async () => {
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json(runningDetailFixture),
      ),
    )
    await renderApp({
      path: DETAIL_PATH,
      user: {
        id: 'u-limited',
        userName: 'limited',
        displayName: 'Limited User',
        email: 'limited@example.com',
        mustChangePassword: false,
        roles: [],
        permissions: ['audit.view'],
      },
    })
    await screen.findByText(TEST_EXECUTION_ID)
    expect(screen.queryByRole('button', { name: /cancel execution/i })).not.toBeInTheDocument()
  })

  it('shows error when API call fails', async () => {
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () => HttpResponse.error()),
    )
    await renderApp({ path: DETAIL_PATH })
    expect(await screen.findByText(/failed to load execution/i)).toBeInTheDocument()
  })

  it('renders Variables section with expand/collapse control', async () => {
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json(runningDetailFixture),
      ),
    )
    await renderApp({ path: DETAIL_PATH })
    expect(await screen.findByText(/execution variables/i)).toBeInTheDocument()
  })

  it('includes NOT-BACKUP copy', async () => {
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json(runningDetailFixture),
      ),
    )
    await renderApp({ path: DETAIL_PATH })
    expect(await screen.findByText(/operational state/i)).toBeInTheDocument()
  })

  it('renders back navigation link', async () => {
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json(runningDetailFixture),
      ),
    )
    await renderApp({ path: DETAIL_PATH })
    await screen.findByText(TEST_EXECUTION_ID)
    expect(screen.getByRole('button', { name: /back to executions list/i })).toBeInTheDocument()
  })

  it('cancels execution and invalidates query on success', async () => {
    const user = setupUser()
    let cancelCalled = false
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json(runningDetailFixture),
      ),
      http.post(`/api/workflows/executions/${TEST_EXECUTION_ID}/cancel`, () => {
        cancelCalled = true
        return new HttpResponse(null, { status: 204 })
      }),
    )
    await renderApp({
      path: DETAIL_PATH,
      user: {
        id: 'u-admin',
        userName: 'admin',
        displayName: 'Admin User',
        email: 'admin@example.com',
        mustChangePassword: false,
        roles: ['Administrator'],
        permissions: ['audit.view', 'home.manage'],
      },
    })
    const cancelBtn = await screen.findByRole('button', { name: /cancel execution/i })
    await user.click(cancelBtn)
    expect(cancelCalled).toBe(true)
  })
})

describe('ExecutionDetailPage — a run whose version is no longer known', () => {
  it('says the version is not reported', async () => {
    server.use(
      http.get(`/api/workflows/executions/${TEST_EXECUTION_ID}`, () =>
        HttpResponse.json({ ...completedDetailFixture, workflowVersion: 0 }),
      ),
    )
    await renderApp({ path: DETAIL_PATH })

    const label = await screen.findByText('Version')

    expect(label.parentElement).toHaveTextContent('VersionNot reported')
  })
})
