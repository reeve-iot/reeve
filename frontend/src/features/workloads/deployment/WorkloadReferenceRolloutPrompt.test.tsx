import { cleanup, screen, waitFor } from '@testing-library/react'
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { setupServer } from 'msw/node'
import { render } from '../../../test/render'
import { queryClient } from '../../../lib/queryClient'
import { WorkloadReferenceRolloutPrompt } from './WorkloadReferenceRolloutPrompt'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'

const id = '22222222-2222-2222-2222-222222222222'
const server = setupServer()

beforeAll(() => server.listen({ onUnhandledRequest: 'error' }))
afterAll(() => server.close())
afterEach(() => { cleanup(); server.resetHandlers() })
beforeEach(() => queryClient.clear())

describe('WorkloadReferenceRolloutPrompt', () => {
  it('offers approval for an unapproved provider secret and refetches after approval', async () => {
    let reads = 0
    server.use(
      http.get(`/api/workloads/${id}/references/pending`, () => {
        reads += 1
        return HttpResponse.json({ items: reads === 1
          ? [{ parameterName: 'database.password', reference: 'secret://db/password', state: 'AwaitingApproval' }]
          : [] })
      }),
      http.post(`/api/workloads/${id}/references/approve`, () => new HttpResponse(null, { status: 204 })),
    )
    const user = await import('@testing-library/user-event').then((m) => m.default.setup())
    render(<WorkloadReferenceRolloutPrompt instanceId={id} />)

    expect(await screen.findByText('A secret changed in the provider — redeploy to apply it.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Approve and redeploy' }))
    await waitFor(() => expect(reads).toBeGreaterThan(1))
    await waitFor(() => expect(screen.queryByText('A secret changed in the provider — redeploy to apply it.')).not.toBeInTheDocument())
  })

  it('offers approval for unreadable approval state and withholds it when resolution failed', async () => {
    server.use(http.get(`/api/workloads/${id}/references/pending`, () => HttpResponse.json({ items: [
      { parameterName: 'cache.password', reference: 'secret://cache/password', state: 'ApprovalStateUnavailable' },
      { parameterName: 'smtp.password', reference: 'secret://smtp/password', state: 'ResolutionFailed' },
    ] })))
    render(<WorkloadReferenceRolloutPrompt instanceId={id} />)

    expect(await screen.findByText('The saved approval state is unavailable. Approve to recover it and redeploy.')).toBeInTheDocument()
    expect(screen.getByText('The secret reference could not be resolved. Fix the provider before redeploying.')).toBeInTheDocument()
    expect(screen.getAllByRole('button', { name: 'Approve and redeploy' })).toHaveLength(1)
  })
})

describe('WorkloadReferenceRolloutPrompt with workload operations switched off', () => {
  it('keeps the pending reference visible and disables the approval', async () => {
    server.use(http.get(`/api/workloads/${id}/references/pending`, () => HttpResponse.json({ items: [
      { parameterName: 'database.password', reference: 'secret://db/password', state: 'AwaitingApproval' },
    ] })))
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], workloadOperations: false }),
    })

    try {
      render(<WorkloadReferenceRolloutPrompt instanceId={id} />)

      expect(await screen.findByText('A secret changed in the provider — redeploy to apply it.')).toBeInTheDocument()
      expect(screen.getByRole('button', { name: 'Approve and redeploy' })).toBeDisabled()
    } finally {
      useAuthStore.setState({ status: 'unknown', user: null })
    }
  })
})
