import { act, cleanup, screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { beforeAll, describe, expect, it } from 'vitest'
import { render, renderApp, warmUpRoute } from '../../../../../test/render'
import { server } from '../../../../../test/server'
import { buildUser } from '../../../../../test/fixtures'
import { useAuthStore } from '../../../../auth/authStore'
import { setupUser } from '../../../../../test/userEvent'
import { pluginRunsPath } from '../pluginRuns'
import { ExecutionListPage } from '../ExecutionListPage'
import type { WorkflowExecutionSummaryResponse } from '../../../../../contracts/automationContracts'

const TEST_EXECUTION_ID = 'e1e1e1e1-e1e1-4e1e-8e1e-e1e1e1e1e1e1'
const TEST_WORKFLOW_ID = 'a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a1a1'
const CANCEL_LIVE_RUN = /cancel the run of workflow a1a1a1a1 started/i

function applied(filters: string) {
  return { headers: { 'Reeve-Applied-Filters': filters } }
}

const executionSummaryFixture: WorkflowExecutionSummaryResponse[] = [
  {
    executionId: TEST_EXECUTION_ID,
    workflowId: TEST_WORKFLOW_ID,
    workflowVersion: 3,
    status: 'Running',
    currentBlockPath: 'root/SendEmail',
    triggerSource: 'StateChange',
    startedAtUtc: '2026-05-25T10:00:00Z',
    completedAtUtc: null,
    lastTransitionUtc: '2026-05-25T10:00:05Z',
    waitUntilUtc: null,
    waitForEventKey: null,
    failureReason: null,
  },
  {
    executionId: 'e2e2e2e2-e2e2-4e2e-8e2e-e2e2e2e2e2e2',
    workflowId: TEST_WORKFLOW_ID,
    workflowVersion: 3,
    status: 'Completed',
    currentBlockPath: '',
    triggerSource: 'Cron',
    startedAtUtc: '2026-05-25T09:00:00Z',
    completedAtUtc: '2026-05-25T09:00:03Z',
    lastTransitionUtc: '2026-05-25T09:00:03Z',
    waitUntilUtc: null,
    waitForEventKey: null,
    failureReason: null,
  },
]

beforeAll(async () => {
  server.use(
    http.get('/api/workflows/executions', () => HttpResponse.json(executionSummaryFixture)),
  )
  await warmUpRoute(
    { path: '/app/admin/workflows/executions' },
    (wait) => screen.findByText('StateChange', {}, wait),
  )
})

describe('ExecutionListPage', () => {
  it('renders the heading and NOT-BACKUP copy', async () => {
    server.use(
      http.get('/api/workflows/executions', () => HttpResponse.json([])),
    )
    await renderApp({ path: '/app/admin/workflows/executions' })
    expect(await screen.findByRole('heading', { name: /workflow executions/i })).toBeInTheDocument()
    expect(await screen.findByText(/operational state/i)).toBeInTheDocument()
  })

  it('shows a permission error for users without audit.view', async () => {
    await renderApp({
      path: '/app/admin/workflows/executions',
      user: {
        id: 'u-no-perm',
        userName: 'noperm',
        displayName: 'No Perm',
        email: 'no@example.com',
        mustChangePassword: false,
        roles: [],
        permissions: ['devices.view'],
      },
    })
    expect(await screen.findByText(/do not have permission/i)).toBeInTheDocument()
  })

  it('shows a permission error for automations.manage user without audit.view', async () => {
    await renderApp({
      path: '/app/admin/workflows/executions',
      user: {
        id: 'u-auto-only',
        userName: 'autoonly',
        displayName: 'Auto Only',
        email: 'auto@example.com',
        mustChangePassword: false,
        roles: ['Power User'],
        permissions: ['automations.manage', 'devices.view', 'devices.control'],
      },
    })
    expect(await screen.findByText(/do not have permission/i)).toBeInTheDocument()
  })

  it('renders execution rows with status chips', async () => {
    server.use(
      http.get('/api/workflows/executions', () => HttpResponse.json(executionSummaryFixture)),
    )
    await renderApp({ path: '/app/admin/workflows/executions' })
    expect(await screen.findByText('Running')).toBeInTheDocument()
    expect(screen.getByText('Completed')).toBeInTheDocument()
  })

  it('shows empty-state message when no executions match', async () => {
    server.use(
      http.get('/api/workflows/executions', () => HttpResponse.json([])),
    )
    await renderApp({ path: '/app/admin/workflows/executions' })
    expect(await screen.findByText(/no executions found/i)).toBeInTheDocument()
  })

  it('shows trigger source in the table', async () => {
    server.use(
      http.get('/api/workflows/executions', () => HttpResponse.json(executionSummaryFixture)),
    )
    await renderApp({ path: '/app/admin/workflows/executions' })
    expect(await screen.findByText('StateChange')).toBeInTheDocument()
    expect(screen.getByText('Cron')).toBeInTheDocument()
  })

  it('renders column headers', async () => {
    server.use(
      http.get('/api/workflows/executions', () => HttpResponse.json(executionSummaryFixture)),
    )
    await renderApp({ path: '/app/admin/workflows/executions' })
    expect(await screen.findByText('Execution ID')).toBeInTheDocument()
    expect(screen.getAllByText('Workflow ID').length).toBeGreaterThanOrEqual(1)
    expect(screen.getByText('Version')).toBeInTheDocument()
    expect(screen.getByText('Trigger')).toBeInTheDocument()
    expect(screen.getByText('Started')).toBeInTheDocument()
    expect(screen.getByText('Last transition')).toBeInTheDocument()
  })

  it('shows an error message on API failure', async () => {
    server.use(
      http.get('/api/workflows/executions', () => HttpResponse.error()),
    )
    await renderApp({ path: '/app/admin/workflows/executions' })
    expect(await screen.findByText(/failed to load executions/i)).toBeInTheDocument()
  })

  it('renders filter bar controls', async () => {
    server.use(
      http.get('/api/workflows/executions', () => HttpResponse.json([])),
    )
    await renderApp({ path: '/app/admin/workflows/executions' })
    expect(screen.getByRole('button', { name: /apply/i })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /clear/i })).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /workflow id/i })).toBeInTheDocument()
  })

  it('renders pagination controls', async () => {
    server.use(
      http.get('/api/workflows/executions', () => HttpResponse.json([])),
    )
    await renderApp({ path: '/app/admin/workflows/executions' })
    expect(await screen.findByRole('button', { name: /previous/i })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /next/i })).toBeInTheDocument()
    expect(screen.getByText('Page 1')).toBeInTheDocument()
  })

  it('asks for the runs of a plugin in every live status when opened from the plugin page', async () => {
    const asked: URLSearchParams[] = []
    server.use(
      http.get('/api/workflows/executions', ({ request }) => {
        asked.push(new URL(request.url).searchParams)
        return HttpResponse.json([executionSummaryFixture[0]], applied('status, pluginTypeId'))
      }),
    )
    await renderApp({ path: pluginRunsPath('acme.notify') })

    expect(await screen.findByTestId('plugin-runs-scope')).toHaveTextContent('acme.notify')
    await waitFor(() => expect(asked.length).toBeGreaterThan(0))
    const last = asked[asked.length - 1]
    expect(last.get('pluginTypeId')).toBe('acme.notify')
    expect(last.getAll('status')).toEqual(['Pending', 'Running', 'Sleeping', 'Waiting', 'Suspended'])
  })

  it('shows no runs and no cancel when a replica answered without applying the plugin filter', async () => {
    server.use(
      http.get('/api/workflows/executions', () => HttpResponse.json(executionSummaryFixture)),
    )
    await renderApp({ path: pluginRunsPath('acme.notify') })

    expect(await screen.findByTestId('filter-not-applied')).toHaveTextContent(/did not filter by plugin/i)
    expect(screen.queryByTestId('plugin-runs-scope')).not.toBeInTheDocument()
    expect(screen.queryByText('StateChange')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: CANCEL_LIVE_RUN })).not.toBeInTheDocument()
  })

  it('lists the runs of several statuses only when the replica says it applied them all', async () => {
    let filters = ''
    server.use(
      http.get('/api/workflows/executions', () => HttpResponse.json(executionSummaryFixture, applied(filters))),
    )
    await renderApp({ path: '/app/admin/workflows/executions?status=Running&status=Suspended' })
    expect(await screen.findByTestId('filter-not-applied')).toHaveTextContent(/several statuses/i)

    cleanup()
    filters = 'status'
    await renderApp({ path: '/app/admin/workflows/executions?status=Running&status=Sleeping' })
    expect(await screen.findByText('StateChange')).toBeInTheDocument()
    expect(screen.queryByTestId('filter-not-applied')).not.toBeInTheDocument()
  })

  it('follows the address when it changes while the page is open', async () => {
    const asked: URLSearchParams[] = []
    server.use(
      http.get('/api/workflows/executions', ({ request }) => {
        asked.push(new URL(request.url).searchParams)
        return HttpResponse.json(Array.from({ length: 50 }, (_, index) => ({
          ...executionSummaryFixture[1],
          executionId: `e3e3e3e3-e3e3-4e3e-8e3e-${String(index).padStart(12, '0')}`,
        })), applied('status, pluginTypeId'))
      }),
    )
    const user = setupUser()
    const { router } = await renderApp({ path: pluginRunsPath('acme.notify') })
    expect(await screen.findByRole('textbox', { name: /plugin type/i })).toHaveValue('acme.notify')
    await user.click(await screen.findByRole('button', { name: /next/i }))
    expect(await screen.findByText('Page 2')).toBeInTheDocument()

    await act(() => router.navigate('/app/admin/workflows/executions'))

    expect(await screen.findByText('Page 1')).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /plugin type/i })).toHaveValue('')
    await waitFor(() => expect(asked[asked.length - 1].get('pluginTypeId')).toBeNull())
  })

  it('applies the live statuses at once', async () => {
    const asked: URLSearchParams[] = []
    server.use(
      http.get('/api/workflows/executions', ({ request }) => {
        asked.push(new URL(request.url).searchParams)
        return HttpResponse.json([], applied('status'))
      }),
    )
    const user = setupUser()
    await renderApp({ path: '/app/admin/workflows/executions' })
    await screen.findByText(/no executions found/i)

    await user.click(screen.getByRole('button', { name: /live only/i }))

    await waitFor(() =>
      expect(asked[asked.length - 1].getAll('status')).toEqual(['Pending', 'Running', 'Sleeping', 'Waiting', 'Suspended']),
    )
  })

  it('sends several chosen statuses and the plugin type as filters', async () => {
    const asked: URLSearchParams[] = []
    server.use(
      http.get('/api/workflows/executions', ({ request }) => {
        asked.push(new URL(request.url).searchParams)
        return HttpResponse.json([])
      }),
    )
    const user = setupUser()
    await renderApp({ path: '/app/admin/workflows/executions' })
    await screen.findByText(/no executions found/i)

    await user.click(screen.getByRole('combobox', { name: /statuses/i }))
    const options = await screen.findByRole('listbox')
    await user.click(within(options).getByRole('option', { name: /suspended/i }))
    await user.click(within(options).getByRole('option', { name: /^running/i }))
    await user.keyboard('{Escape}')
    await user.type(screen.getByRole('textbox', { name: /plugin type/i }), 'acme.notify')
    await user.click(screen.getByRole('button', { name: /apply/i }))

    await waitFor(() => expect(asked[asked.length - 1].get('pluginTypeId')).toBe('acme.notify'))
    expect(asked[asked.length - 1].getAll('status')).toEqual(['Running', 'Suspended'])
  })

  it('cancels a live run from the list and refreshes it, and offers no cancel for an ended run', async () => {
    let cancelled: string | null = null
    server.use(
      http.get('/api/workflows/executions', () =>
        HttpResponse.json(
          executionSummaryFixture.map((row) =>
            row.executionId === cancelled ? { ...row, status: 'Cancelled' } : row,
          ),
        ),
      ),
      http.post('/api/workflows/executions/:id/cancel', ({ params }) => {
        cancelled = String(params.id)
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const user = setupUser()
    await renderApp({ path: '/app/admin/workflows/executions' })

    const cancel = await screen.findByRole('button', { name: CANCEL_LIVE_RUN })
    expect(screen.getAllByRole('button', { name: /cancel the run/i })).toHaveLength(1)
    await user.click(cancel)

    await waitFor(() => expect(cancelled).toBe(TEST_EXECUTION_ID))
    await waitFor(() =>
      expect(screen.queryByRole('button', { name: CANCEL_LIVE_RUN })).not.toBeInTheDocument(),
    )
    expect(screen.getAllByText('Cancelled').length).toBeGreaterThan(0)
  })

  it('shows why a cancel was refused', async () => {
    server.use(
      http.get('/api/workflows/executions', () => HttpResponse.json(executionSummaryFixture)),
      http.post('/api/workflows/executions/:id/cancel', () =>
        HttpResponse.json(
          { status: 409, title: 'Conflict', detail: "Execution is already in terminal status 'Completed' and cannot be cancelled." },
          { status: 409 },
        ),
      ),
    )
    const user = setupUser()
    await renderApp({ path: '/app/admin/workflows/executions' })

    await user.click(await screen.findByRole('button', { name: CANCEL_LIVE_RUN }))

    expect(await screen.findByRole('alert')).toHaveTextContent(/cannot be cancelled/i)
  })

  it('offers no cancel to a viewer without home.manage', async () => {
    server.use(
      http.get('/api/workflows/executions', () => HttpResponse.json(executionSummaryFixture)),
    )
    await renderApp({
      path: '/app/admin/workflows/executions',
      user: buildUser(['audit.view']),
    })

    expect(await screen.findByText('StateChange')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /cancel the run/i })).not.toBeInTheDocument()
    expect(screen.queryByText('Actions')).not.toBeInTheDocument()
  })
})

describe('ExecutionListPage signed out', () => {
  it('renders its permission message instead of crashing when nobody is signed in', async () => {
    useAuthStore.setState({ status: 'anonymous', user: null })

    render(<ExecutionListPage />)

    expect(await screen.findByText(/do not have permission/i)).toBeInTheDocument()
  })
})

describe('ExecutionListPage — a run whose version is no longer known', () => {
  it('says the version is not reported', async () => {
    server.use(
      http.get('/api/workflows/executions', () =>
        HttpResponse.json([{ ...executionSummaryFixture[1], workflowVersion: 0 }]),
      ),
    )
    await renderApp({ path: '/app/admin/workflows/executions' })

    const row = (await screen.findByText('Cron')).closest('tr')!

    expect(within(row).getByText('Not reported')).toBeInTheDocument()
    expect(within(row).queryByText('0')).not.toBeInTheDocument()
  })
})
