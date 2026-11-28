import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { buildUser } from '../../test/fixtures'
import { useAuthStore } from '../auth/authStore'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { alertPage, wireAlert } from '../../test/systemFixtures'
import { AreaTabLabel } from './TabBadge'
import type { SystemTab } from './systemTabs'

const CLUSTER_TAB: SystemTab = { id: 'cluster', label: 'Cluster', path: 'cluster', permissions: [], area: 'Cluster' }

function serveStore(alerts: Record<string, unknown>[]) {
  const served = { count: 0 }
  server.use(http.get('/api/alerts', ({ request }) => {
    served.count += 1
    const params = new URL(request.url).searchParams
    const box = params.get('box')
    const onlyAttention = params.get('needsAttention') === 'true'
    const rows = alerts.filter((a) => (!box || a.box === box) && (!onlyAttention || a.needsAttention === true))
    return HttpResponse.json(alertPage(rows))
  }))
  return served
}

describe('AreaTabLabel', () => {
  beforeEach(() => {
    queryClient.clear()
    useAuthStore.setState({ user: buildUser(['home.manage'], ['Operator']) })
  })

  afterEach(() => useAuthStore.setState({ user: null }))

  it('counts the open alerts of its own box that need attention', async () => {
    serveStore([
      wireAlert({ box: 'Cluster' }),
      wireAlert({ box: 'Cluster', severity: 'Critical' }),
      wireAlert({ box: 'Security' }),
    ])

    render(<AreaTabLabel tab={CLUSTER_TAB} />)

    expect(await screen.findByLabelText('2 need attention')).toBeInTheDocument()
  })

  it('does not count an acknowledged alert', async () => {
    serveStore([wireAlert({ box: 'Cluster', needsAttention: false, acknowledged: true }), wireAlert({ box: 'Cluster' })])

    render(<AreaTabLabel tab={CLUSTER_TAB} />)

    expect(await screen.findByLabelText('1 need attention')).toBeInTheDocument()
  })

  it('shows a bare label when every alert is acknowledged or silenced', async () => {
    const served = serveStore([
      wireAlert({ box: 'Cluster', needsAttention: false, acknowledged: true }),
      wireAlert({ box: 'Cluster', needsAttention: false, suppressed: true }),
    ])

    render(<AreaTabLabel tab={CLUSTER_TAB} />)

    await waitFor(() => expect(served.count).toBeGreaterThan(0))
    expect(screen.getByText('Cluster')).toBeInTheDocument()
    expect(screen.queryByLabelText(/need attention/)).not.toBeInTheDocument()
  })
})
