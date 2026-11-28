import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { PluginReplicaOutcomesPanel } from './PluginReplicaOutcomesPanel'

function outcomes(body: Record<string, unknown>) {
  server.use(http.get('/api/plugins/types/:pluginTypeId/replica-outcomes', () => HttpResponse.json(body)))
}

describe('PluginReplicaOutcomesPanel', () => {
  afterEach(() => {
    vi.useRealTimers()
  })

  it('shows each replica with its own update and uninstall outcome, and a peer that reported nothing', async () => {
    outcomes({
      pluginTypeId: 'acme.notify',
      replicas: [
        {
          replicaId: 'replica-a',
          isServing: true,
          reported: true,
          update: { version: '2.0.0', result: 'afterRestart', reason: 'block `acme.notify.send` changed shape', refused: [] },
          uninstall: { result: 'kept', runCount: 2, reason: null },
        },
        {
          replicaId: 'replica-b',
          isServing: false,
          reported: true,
          update: { version: '2.0.0', result: 'swapped', reason: null, refused: [] },
          uninstall: { result: 'removed', runCount: 0, reason: null },
        },
        { replicaId: 'replica-c', isServing: false, reported: false },
      ],
    })
    render(<PluginReplicaOutcomesPanel pluginTypeId="acme.notify" runsPath="/app/admin/workflows/executions?pluginTypeId=acme.notify" />)

    const panel = await screen.findByTestId('replica-outcomes')
    const rows = within(panel).getAllByRole('row').slice(1)
    expect(rows[0]).toHaveTextContent(/replica-a.*this replica/i)
    expect(rows[0]).toHaveTextContent(/after restart at v2\.0\.0.*changed shape/i)
    expect(rows[0]).toHaveTextContent(/kept until restart.*2 live runs used them at the uninstall/i)
    expect(rows[1]).toHaveTextContent(/swapped live at v2\.0\.0/i)
    expect(rows[1]).toHaveTextContent(/blocks removed/i)
    expect(rows[2]).toHaveTextContent(/no report/i)
    expect(within(panel).getByRole('link', { name: /live runs that still use this plugin/i })).toHaveAttribute(
      'href',
      '/app/admin/workflows/executions?pluginTypeId=acme.notify',
    )
  })

  it('keeps refreshing until a replica that has not recorded the uninstall yet catches up', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const updated = { version: '2.7.0', result: 'swapped', reason: null, refused: [] }
    const removed = { result: 'removed', runCount: 0, reason: null }
    let reads = 0
    server.use(http.get('/api/plugins/types/:pluginTypeId/replica-outcomes', () => {
      reads += 1
      return HttpResponse.json({
        pluginTypeId: 'acme.notify',
        replicas: [
          { replicaId: 'replica-a', isServing: true, reported: true, update: updated, uninstall: removed },
          { replicaId: 'replica-b', isServing: false, reported: true, update: updated, uninstall: reads > 1 ? removed : null },
        ],
      })
    }))
    render(<PluginReplicaOutcomesPanel pluginTypeId="acme.notify" runsPath={null} />)

    const panel = await screen.findByTestId('replica-outcomes')
    expect(within(panel).getAllByRole('row')[2]).toHaveTextContent(/none recorded/i)

    await vi.advanceTimersByTimeAsync(2500)

    await waitFor(() => expect(within(panel).getAllByRole('row')[2]).toHaveTextContent(/blocks removed/i))
    const readsWhenSettled = reads
    await vi.advanceTimersByTimeAsync(10_000)
    expect(reads).toBe(readsWhenSettled)
  })

  it('stays hidden while no replica recorded a block outcome for the plugin', async () => {
    let asked = false
    server.use(
      http.get('/api/plugins/types/:pluginTypeId/replica-outcomes', () => {
        asked = true
        return HttpResponse.json({
          pluginTypeId: 'acme.notify',
          replicas: [{ replicaId: 'replica-a', isServing: true, reported: true, update: null, uninstall: null }],
        })
      }),
    )
    render(<PluginReplicaOutcomesPanel pluginTypeId="acme.notify" runsPath={null} />)

    await waitFor(() => expect(asked).toBe(true))
    expect(screen.queryByTestId('replica-outcomes')).not.toBeInTheDocument()
  })

  it('says only this replica is shown when the other replicas could not be listed', async () => {
    outcomes({
      pluginTypeId: 'acme.notify',
      replicas: [{ replicaId: 'replica-a', isServing: true, reported: true, uninstall: { result: 'waiting', runCount: 0, reason: null } }],
      censusFault: 'the cluster members omit this replica',
    })
    render(<PluginReplicaOutcomesPanel pluginTypeId="acme.notify" runsPath={null} />)

    const panel = await screen.findByTestId('replica-outcomes')
    expect(panel).toHaveTextContent(/only this replica is shown/i)
    expect(panel).toHaveTextContent(/waiting for live runs/i)
    expect(within(panel).queryByRole('link')).not.toBeInTheDocument()
  })

  it('says the outcomes are not available when a replica does not know the endpoint', async () => {
    server.use(
      http.get('/api/plugins/types/:pluginTypeId/replica-outcomes', () =>
        HttpResponse.json({ status: 404, title: 'Not Found' }, { status: 404 }),
      ),
    )
    render(<PluginReplicaOutcomesPanel pluginTypeId="acme.notify" runsPath={null} />)

    expect(await screen.findByTestId('replica-outcomes-unavailable')).toHaveTextContent(/not available on this replica/i)
    expect(screen.queryByTestId('replica-outcomes-error')).not.toBeInTheDocument()
  })

  it('reports a failed load instead of showing nothing', async () => {
    server.use(http.get('/api/plugins/types/:pluginTypeId/replica-outcomes', () => HttpResponse.error()))
    render(<PluginReplicaOutcomesPanel pluginTypeId="acme.notify" runsPath={null} />)

    expect(await screen.findByTestId('replica-outcomes-error')).toBeInTheDocument()
  })
})
