import { act, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { useQuery } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import { render, renderWithDataRouter } from '../../test/render'
import { buildUser } from '../../test/fixtures'
import { server } from '../../test/server'
import { apiClient } from '../../lib/api'
import { api } from '../../lib/http'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { relayDeviceHubConnected, relayDeviceModelFindingsChanged } from '../../lib/deviceFindingsEvents'
import { useAuthStore } from '../auth/authStore'
import { useSystemStatus } from '../system/useSystemStatus'
import { statusResponse } from '../../test/systemFixtures'
import { DisabledAutomationNotice } from './DisabledAutomationNotice'
import { AlertList } from './AlertList'
import { AlertRow } from './AlertRow'
import { docsLink, fixLink } from './alertLinks'
import { FindingList } from './FindingList'
import { findingPushAffects } from './findingPush'
import { useAlerts, useSubjectAlerts } from './useAlerts'
import type { Alert } from '../../contracts/alertContracts'

const id = '77777777-7777-7777-7777-777777777777'
const deviceId = '11111111-1111-1111-1111-111111111111'
const workflowId = '22222222-2222-2222-2222-222222222222'
const otherId = '33333333-3333-3333-3333-333333333333'

function wireAlert(overrides: Record<string, unknown> = {}) {
  return {
    id, kind: 'device.dependencies_broken', box: 'AutomationsAndDevices', lifecycle: 'Condition', severity: 'Error', state: 'Open', active: true,
    message: 'Dependencies are broken', fixHint: 'Repair the device', repairFlowId: null, docsPath: 'docs/operations/troubleshooting.md#device-model-changes', docsUrl: null,
    fixRoute: `/app/devices/${deviceId}`, parameters: {}, pluginInstanceId: null, occurrence: 1, occurrenceCount: 1,
    firstSeenAtUtc: '2026-01-01T00:00:00Z', lastSeenAtUtc: '2026-01-01T00:00:00Z', resolvedAtUtc: null, attentionEpoch: 1,
    attentionSinceUtc: '2026-01-01T00:00:00Z', needsAttention: true, suppressed: false, acknowledged: false, acknowledgedBy: null,
    acknowledgedAtUtc: null, suppressions: [], canAct: true, metadataJson: null, ...overrides,
  }
}

function wireFinding(overrides: Record<string, unknown> = {}) {
  return {
    id: otherId, deviceId, objectType: 'automation', objectId: id, reference: 'x', code: 'missing', message: 'Missing input',
    severity: 'Error', modelEventId: null, createdAtUtc: '2026-01-01T00:00:00Z', clearedAtUtc: null, ...overrides,
  }
}

const snoozed = { mode: 'Snoozed', severity: 'Error', untilUtc: '2026-01-02T00:00:00Z', setAtUtc: '2026-01-01T00:00:00Z', setBy: null, note: null }
const silenced = { ...snoozed, mode: 'Silenced', untilUtc: null }

function signIn() {
  useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
}

function asAlert(overrides: Record<string, unknown> = {}) {
  return wireAlert(overrides) as unknown as Alert
}

async function openMenu(user: ReturnType<typeof setupUser>) {
  await user.click(screen.getByRole('button', { name: /actions for/i }))
}

const noFetchInFlight = () => waitFor(() => expect(queryClient.isFetching()).toBe(0))

describe('AlertRow actions', () => {
  it('offers three snooze durations and posts the chosen one', async () => {
    const bodies: unknown[] = []
    server.use(http.post(`/api/alerts/${id}/snooze`, async ({ request }) => {
      bodies.push(await request.json())
      return HttpResponse.json(wireAlert())
    }))
    const user = setupUser()
    render(<AlertRow alert={asAlert()} />)
    for (const [label, duration] of [['Snooze 1 hour', '1h'], ['Snooze 1 day', '1d'], ['Snooze 7 days', '7d']] as const) {
      await openMenu(user)
      await user.click(await screen.findByRole('menuitem', { name: label }))
      await waitFor(() => expect(bodies).toContainEqual({ duration }))
    }
    expect(bodies).toHaveLength(3)
  })

  it('silences forever and acknowledges through their routes', async () => {
    const calls: string[] = []
    server.use(
      http.post(`/api/alerts/${id}/silence`, () => { calls.push('silence'); return HttpResponse.json(wireAlert()) }),
      http.post(`/api/alerts/${id}/acknowledge`, () => { calls.push('acknowledge'); return HttpResponse.json(wireAlert()) }),
    )
    const user = setupUser()
    render(<AlertRow alert={asAlert()} />)
    await openMenu(user)
    await user.click(await screen.findByRole('menuitem', { name: 'Silence forever' }))
    await waitFor(() => expect(calls).toEqual(['silence']))
    await openMenu(user)
    await user.click(await screen.findByRole('menuitem', { name: 'Acknowledge' }))
    await waitFor(() => expect(calls).toEqual(['silence', 'acknowledge']))
  })

  it('re-reads the system status after an action, so the status line does not wait for the push', async () => {
    let statusReads = 0
    server.use(
      http.get('/api/system/status', () => { statusReads += 1; return HttpResponse.json(statusResponse()) }),
      http.post(`/api/alerts/${id}/acknowledge`, () => HttpResponse.json(wireAlert())),
    )
    signIn()
    function StatusProbe() { useSystemStatus(); return null }
    const user = setupUser()
    render(<><StatusProbe /><AlertRow alert={asAlert()} /></>)
    await waitFor(() => expect(statusReads).toBe(1))

    await openMenu(user)
    await user.click(await screen.findByRole('menuitem', { name: 'Acknowledge' }))

    await waitFor(() => expect(statusReads).toBe(2))
  })

  it('offers Unsnooze for a snoozed alert and sends DELETE on the snooze route', async () => {
    let method: string | null = null
    server.use(http.delete(`/api/alerts/${id}/snooze`, ({ request }) => { method = request.method; return HttpResponse.json(wireAlert()) }))
    const user = setupUser()
    render(<AlertRow alert={asAlert({ suppressions: [snoozed] })} />)
    await openMenu(user)
    expect(screen.queryByRole('menuitem', { name: 'Unsilence' })).not.toBeInTheDocument()
    await user.click(await screen.findByRole('menuitem', { name: 'Unsnooze' }))
    await waitFor(() => expect(method).toBe('DELETE'))
  })

  it('offers Unsilence instead of Silence for a silenced alert and sends DELETE on the silence route', async () => {
    let method: string | null = null
    server.use(http.delete(`/api/alerts/${id}/silence`, ({ request }) => { method = request.method; return HttpResponse.json(wireAlert()) }))
    const user = setupUser()
    render(<AlertRow alert={asAlert({ suppressions: [silenced] })} />)
    await openMenu(user)
    expect(screen.queryByRole('menuitem', { name: 'Silence forever' })).not.toBeInTheDocument()
    await user.click(await screen.findByRole('menuitem', { name: 'Unsilence' }))
    await waitFor(() => expect(method).toBe('DELETE'))
  })

  it('shows the server refusal when there is nothing to remove', async () => {
    server.use(http.delete(`/api/alerts/${id}/snooze`, () => HttpResponse.json(
      { title: 'Conflict', status: 409, detail: 'The alert has no such snooze or silence.' }, { status: 409 })))
    const user = setupUser()
    render(<AlertRow alert={asAlert({ suppressions: [snoozed] })} />)
    await openMenu(user)
    await user.click(await screen.findByRole('menuitem', { name: 'Unsnooze' }))
    expect(await screen.findByText('The alert has no such snooze or silence.')).toBeInTheDocument()
  })

  it('shows no actions when the caller may not act, and no Acknowledge once acknowledged', async () => {
    const user = setupUser()
    const { unmount } = render(<AlertRow alert={asAlert({ canAct: false })} />)
    expect(screen.queryByRole('button', { name: /actions for/i })).not.toBeInTheDocument()
    unmount()
    render(<AlertRow alert={asAlert({ acknowledged: true })} />)
    await openMenu(user)
    expect(screen.queryByRole('menuitem', { name: 'Acknowledge' })).not.toBeInTheDocument()
  })

  it('names the row by its message and shows the severity as text', () => {
    render(<AlertRow alert={asAlert({ severity: 'Critical' })} />)
    expect(screen.getByRole('article', { name: 'Dependencies are broken' })).toBeInTheDocument()
    expect(screen.getByText('Critical')).toBeInTheDocument()
  })

  it('links the fix inside the app and offers no link to a catalogue docs page that nothing serves', () => {
    render(<AlertRow alert={asAlert({ docsPath: 'docs/operations/troubleshooting.md#device-model-changes' })} />)
    expect(screen.getByRole('link', { name: 'Fix' })).toHaveAttribute('href', `/app/devices/${deviceId}`)
    expect(screen.queryByRole('link', { name: 'Documentation' })).not.toBeInTheDocument()
  })

  it('opens a plugin-supplied https docs URL in a new tab and ignores any other scheme', () => {
    expect(docsLink({ docsUrl: 'https://example.com/help' })).toEqual({ href: 'https://example.com/help', external: true })
    expect(docsLink({ docsUrl: 'ftp://example.com/help' })).toBeNull()
    expect(docsLink({ docsUrl: 'http://example.com/help' })).toBeNull()
    expect(docsLink({ docsUrl: 'javascript:alert(1)' })).toBeNull()
    expect(fixLink({ fixRoute: '//evil.example/x' })).toBeNull()
    render(<AlertRow alert={asAlert({ docsUrl: 'https://example.com/help' })} />)
    const link = screen.getByRole('link', { name: 'Documentation' })
    expect(link).toHaveAttribute('target', '_blank')
    expect(link).toHaveAttribute('rel', expect.stringContaining('noopener'))
  })
})

describe('AlertList fix links', () => {
  it('hides the fix link that leads to the page the list is on', () => {
    renderWithDataRouter(
      <AlertList
        alerts={[
          asAlert({ canAct: false }),
          asAlert({ id: otherId, canAct: false, fixRoute: '/app/integrations' }),
        ]}
      />,
      { path: `/app/devices/${deviceId}` },
    )

    expect(screen.getAllByRole('link', { name: 'Fix' }).map((link) => link.getAttribute('href'))).toEqual(['/app/integrations'])
  })
})

describe('alerts hook', () => {
  it('lists every visible alert without a subject and refetches on AlertsChanged', async () => {
    signIn()
    let requests = 0
    let url = ''
    server.use(http.get('/api/alerts', ({ request }) => {
      requests += 1
      url = request.url
      return HttpResponse.json({ items: [wireAlert()], total: 1, attentionCount: 1, criticalCount: 0 })
    }))
    function All() {
      const query = useAlerts({ needsAttention: true, limit: 10 })
      return <>{query.data?.items.map((item) => <AlertRow key={item.id} alert={item} />)}</>
    }
    render(<All />)
    expect(await screen.findByText('Dependencies are broken')).toBeInTheDocument()
    expect(new URL(url).searchParams.get('needsAttention')).toBe('true')
    expect(new URL(url).searchParams.get('limit')).toBe('10')
    const before = requests
    const connection = (globalThis as Record<string, unknown>).__lastSignalRConn as { on: { mock: { calls: Array<[string, () => void]> } } }
    act(() => connection.on.mock.calls.find((call) => call[0] === 'AlertsChanged')![1]())
    await waitFor(() => expect(requests).toBeGreaterThan(before))
  })

  it('starts one refetch per push however many components read the list', async () => {
    signIn()
    server.use(http.get('/api/alerts', () => HttpResponse.json({ items: [wireAlert()], total: 1, attentionCount: 1, criticalCount: 0 })))
    const list = vi.spyOn(apiClient.alerts, 'list')
    function Reader() {
      const query = useAlerts({ needsAttention: true, state: 'Open', limit: 10 })
      return <>{query.data?.items.map((item) => <span key={item.id}>{item.message}</span>)}</>
    }
    render(<><Reader /><Reader /><Reader /></>)
    expect(await screen.findAllByText('Dependencies are broken')).toHaveLength(3)
    await waitFor(() => expect(queryClient.isFetching()).toBe(0))
    const before = list.mock.calls.length
    const connection = (globalThis as Record<string, unknown>).__lastSignalRConn as { on: { mock: { calls: Array<[string, () => void]> } } }
    act(() => connection.on.mock.calls.find((call) => call[0] === 'AlertsChanged')![1]())
    await waitFor(() => expect(queryClient.isFetching()).toBe(0))
    expect(list.mock.calls.length - before).toBe(1)
    list.mockRestore()
  })

  it('filters by subject and a row action refreshes the list', async () => {
    signIn()
    let snoozedNow = false
    let url = ''
    server.use(
      http.get('/api/alerts', ({ request }) => {
        url = request.url
        return HttpResponse.json({ items: [wireAlert({ suppressions: snoozedNow ? [snoozed] : [] })], total: 1, attentionCount: 1, criticalCount: 0 })
      }),
      http.post(`/api/alerts/${id}/snooze`, () => { snoozedNow = true; return HttpResponse.json(wireAlert({ suppressions: [snoozed] })) }),
    )
    function Subject() {
      const query = useSubjectAlerts('Device', deviceId)
      return <>{query.data?.items.map((item) => <AlertRow key={item.id} alert={item} />)}</>
    }
    const user = setupUser()
    render(<Subject />)
    await screen.findByText('Dependencies are broken')
    expect(new URL(url).searchParams.get('subjectType')).toBe('Device')
    expect(new URL(url).searchParams.get('subjectId')).toBe(deviceId)
    await openMenu(user)
    await user.click(await screen.findByRole('menuitem', { name: 'Snooze 1 hour' }))
    expect(await screen.findByText('Snoozed')).toBeInTheDocument()
  })

  it('rejects a response whose enum is not a backend value', async () => {
    server.use(http.get('/api/alerts', () => HttpResponse.json({ items: [wireAlert({ severity: 'Fatal' })], total: 1, attentionCount: 1, criticalCount: 0 })))
    await expect(apiClient.alerts.list()).rejects.toThrow()
  })
})

describe('FindingList', () => {
  const source = { objectType: 'automation', objectId: id } as const

  it('groups an automation\'s findings by severity and object type and refetches on a workflow-only push', async () => {
    signIn()
    let requests = 0
    server.use(http.get('/api/model-findings', ({ request }) => {
      requests += 1
      const params = new URL(request.url).searchParams
      expect([params.get('objectType'), params.get('objectId')]).toEqual(['automation', id])
      return HttpResponse.json([
        wireFinding(),
        wireFinding({ id: id, objectType: 'workflow', objectId: workflowId, message: 'Workflow lost an input', severity: 'Warning' }),
      ])
    }))
    render(<FindingList source={source} />)
    expect(await screen.findByRole('heading', { name: 'Error · Automation' })).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Warning · Workflow' })).toBeInTheDocument()
    const before = requests
    act(() => relayDeviceModelFindingsChanged({ deviceId, objects: [{ objectType: 'workflow', objectId: workflowId }] }))
    await waitFor(() => expect(requests).toBeGreaterThan(before))
  })

  it('refetches an automation\'s list on a push about a called workflow, not only about its own', async () => {
    signIn()
    let requests = 0
    server.use(http.get('/api/model-findings', () => { requests += 1; return HttpResponse.json([wireFinding()]) }))
    render(<FindingList source={source} />)
    expect(await screen.findByRole('heading', { name: 'Error · Automation' })).toBeInTheDocument()
    const before = requests
    act(() => relayDeviceModelFindingsChanged({ deviceId, objects: [{ objectType: 'workflow', objectId: otherId }] }))
    await waitFor(() => expect(requests).toBeGreaterThan(before))
  })

  it('names the object each finding sits on and links to its editor', async () => {
    signIn()
    const sceneId = '44444444-4444-4444-4444-444444444444'
    const profileId = '55555555-5555-4555-8555-555555555555'
    const meterId = '66666666-6666-4666-8666-666666666666'
    server.use(http.get(`/api/devices/${deviceId}/model-findings`, () => HttpResponse.json([
      wireFinding({ objectType: 'scene', objectId: sceneId, objectName: 'Movie night', message: "Channel 3 (Lamp) of device 'Hall' is no longer declared." }),
      wireFinding({ id: sceneId, objectName: 'Porch light', message: 'Porch light reads a removed key' }),
      wireFinding({ id: workflowId, objectType: 'workflow', objectId: workflowId, objectName: 'Night routine', message: 'Workflow lost an input' }),
      wireFinding({ id: profileId, objectType: 'babymonitor', objectId: profileId, objectName: 'Nursery', message: 'Camera gone' }),
      wireFinding({ id: meterId, objectType: 'utility-meter', objectId: meterId, objectName: 'Mains', message: "Capability 'sensor.energy' of device 'Plug' is no longer declared." }),
      wireFinding({ id: otherId, objectType: 'scene', objectId: otherId, objectName: null, message: 'Orphaned scene row' }),
    ])))
    render(<FindingList source={{ deviceId }} />)

    expect(await screen.findByRole('link', { name: 'Movie night' })).toHaveAttribute('href', `/app/scenes?edit=${sceneId}`)
    expect(screen.getByText(/Channel 3 \(Lamp\) of device 'Hall' is no longer declared/)).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Porch light' })).toHaveAttribute('href', `/app/automations?edit=${id}`)
    expect(screen.getByRole('link', { name: 'Night routine' })).toHaveAttribute('href', `/app/workflows?edit=${workflowId}`)
    expect(screen.getByRole('link', { name: 'Nursery' })).toHaveAttribute('href', `/app/baby-monitor?edit=${profileId}`)
    expect(screen.getByRole('link', { name: 'Mains' })).toHaveAttribute('href', `/app/utility/meters?edit=${meterId}`)
    expect(screen.getByText('Scene (removed)')).toBeInTheDocument()
    expect(screen.getAllByRole('link')).toHaveLength(5)
    expect(screen.getByRole('heading', { name: 'Error · Baby monitor profile' })).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Error · Utility meter' })).toBeInTheDocument()
  })

  it('names the object whose editor holds the list instead of linking to it', async () => {
    signIn()
    server.use(http.get('/api/model-findings', () => HttpResponse.json([
      wireFinding({ objectName: 'Porch light', message: 'Own trigger broke' }),
      wireFinding({ id: workflowId, objectType: 'workflow', objectId: workflowId, objectName: 'Night routine', message: 'Workflow lost an input' }),
    ])))
    render(<FindingList source={source} />)

    expect(await screen.findByText('Porch light')).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Porch light' })).not.toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Night routine' })).toBeInTheDocument()
  })

  it('names the open device on its own page, and links a device finding seen from another page', async () => {
    signIn()
    server.use(http.get(`/api/devices/${deviceId}/model-findings`, () => HttpResponse.json([
      wireFinding({ objectType: 'device', objectId: deviceId, objectName: 'Kitchen Light', message: 'Saved label refers to a removed channel' }),
    ])))
    const { unmount } = render(<FindingList source={{ deviceId }} openEditor={{ objectType: 'device', objectId: deviceId }} />)
    expect(await screen.findByText('Kitchen Light')).toBeInTheDocument()
    expect(screen.queryByRole('link')).not.toBeInTheDocument()
    unmount()

    render(<FindingList source={{ deviceId }} />)
    expect(await screen.findByRole('link', { name: 'Kitchen Light' })).toHaveAttribute('href', `/app/logical-devices/${deviceId}`)
  })

  it('leaves out the empty state when asked, so a dialog shows only real findings', async () => {
    signIn()
    server.use(http.get('/api/model-findings', () => HttpResponse.json([])))
    const { container } = render(<FindingList source={source} hideWhenEmpty />)
    await waitFor(() => expect(container.querySelector('section')).toBeNull())
    expect(screen.queryByText('No findings')).not.toBeInTheDocument()
  })

  it('ignores a push about another object', async () => {
    signIn()
    let requests = 0
    server.use(http.get('/api/model-findings', () => { requests += 1; return HttpResponse.json([]) }))
    render(<FindingList source={source} />)
    expect(await screen.findByText('No findings')).toBeInTheDocument()
    act(() => relayDeviceModelFindingsChanged({ deviceId, objects: [{ objectType: 'scene', objectId: otherId }, { objectType: 'automation', objectId: otherId }] }))
    await noFetchInFlight()
    expect(requests).toBe(1)
  })

  it('refetches after the devices hub reconnects', async () => {
    signIn()
    let requests = 0
    server.use(http.get('/api/model-findings', () => { requests += 1; return HttpResponse.json([]) }))
    render(<FindingList source={source} />)
    await screen.findByText('No findings')
    act(() => relayDeviceHubConnected())
    await waitFor(() => expect(requests).toBe(2))
  })

  it('serves a device from the device-wide endpoint and filters pushes by the device', async () => {
    signIn()
    let requests = 0
    server.use(http.get(`/api/devices/${deviceId}/model-findings`, () => {
      requests += 1
      return HttpResponse.json([wireFinding({ objectType: 'scene', message: 'Scene lost a feature' })])
    }))
    render(<FindingList source={{ deviceId }} headingLevel={4} />)
    expect(await screen.findByRole('heading', { level: 4, name: 'Error · Scene' })).toBeInTheDocument()
    act(() => relayDeviceModelFindingsChanged({ deviceId: otherId, objects: [{ objectType: 'scene', objectId: id }] }))
    await noFetchInFlight()
    expect(requests).toBe(1)
    act(() => relayDeviceModelFindingsChanged({ deviceId, objects: [{ objectType: 'automation', objectId: otherId }] }))
    await waitFor(() => expect(requests).toBe(2))
  })

  it('says so when the findings cannot be loaded instead of claiming there are none', async () => {
    signIn()
    server.use(http.get('/api/model-findings', () => new HttpResponse(null, { status: 404 })))
    render(<FindingList source={source} />)
    expect(await screen.findByText('Findings could not be loaded.')).toBeInTheDocument()
    expect(screen.queryByText('No findings')).not.toBeInTheDocument()
  })

  it('matches pushes by object, by workflow and by device, and refetches on an unreadable payload', () => {
    expect(findingPushAffects(source, { deviceId, objects: [{ objectType: 'workflow', objectId: otherId }] })).toBe(true)
    expect(findingPushAffects({ objectType: 'scene', objectId: id }, { deviceId, objects: [{ objectType: 'workflow', objectId: id }] })).toBe(false)
    expect(findingPushAffects({ deviceId }, { deviceId: otherId, objects: [] })).toBe(false)
    expect(findingPushAffects({ deviceId }, 'nonsense')).toBe(true)
  })
})

describe('DisabledAutomationNotice', () => {
  function Probe() {
    useQuery({ queryKey: queryKeys.automation(id), queryFn: () => api.get(`/api/automations/${id}`).then((response) => response.status) })
    return null
  }

  it('says the automation is blocked by device model findings on the real 409 and refetches the automation', async () => {
    signIn()
    const bodies: unknown[] = []
    let reads = 0
    server.use(
      http.put(`/api/automations/${id}/enabled`, async ({ request }) => {
        bodies.push(await request.json())
        return HttpResponse.json({ title: 'Conflict', status: 409, detail: 'blocked', errorCode: 'automation.blocked.device-model' }, { status: 409 })
      }),
      http.get(`/api/automations/${id}`, () => { reads += 1; return HttpResponse.json({}) }),
    )
    const user = setupUser()
    render(<><Probe /><DisabledAutomationNotice automationId={id} reason="Repair the missing input" repairable /></>)
    await waitFor(() => expect(reads).toBe(1))
    await user.click(screen.getByRole('button', { name: 'Enable' }))
    expect(await screen.findByText('This automation is blocked by device model findings.')).toBeInTheDocument()
    expect(bodies).toEqual([{ isEnabled: true }])
    await waitFor(() => expect(reads).toBe(2))
  })

  it('shows any other failure instead of dropping it', async () => {
    signIn()
    server.use(http.put(`/api/automations/${id}/enabled`, () => HttpResponse.json({ title: 'Boom', status: 500, detail: 'Database unavailable' }, { status: 500 })))
    const user = setupUser()
    render(<DisabledAutomationNotice automationId={id} reason={null} repairable />)
    await user.click(screen.getByRole('button', { name: 'Enable' }))
    expect(await screen.findByText('Database unavailable')).toBeInTheDocument()
    expect(screen.queryByText('This automation is blocked by device model findings.')).not.toBeInTheDocument()
  })

  it.each([
    ['device model', 'Disabled because a device it uses changed.'],
    ['workflow inputs changed', "Disabled because its workflow's inputs changed."],
    ['Disabled by an operator', 'Disabled because something it depends on changed.'],
  ])('says the reason %j as a plain sentence', (reason, sentence) => {
    render(<DisabledAutomationNotice automationId={id} reason={reason} repairable={false} />)
    expect(screen.getByRole('status')).toHaveTextContent(sentence)
    expect(screen.queryByText(reason, { exact: false })).not.toBeInTheDocument()
  })

  it('names the recorded cause under the sentence', () => {
    render(<DisabledAutomationNotice automationId={id} reason="device model" detail="Capability 'light.dim' of device 'Porch' is no longer declared." repairable={false} />)
    expect(screen.getByTestId('disabled-automation-cause')).toHaveTextContent("Capability 'light.dim' of device 'Porch' is no longer declared.")
  })

  it('says only the generic sentence when the row has no recorded cause', () => {
    render(<DisabledAutomationNotice automationId={id} reason="device model" detail={null} repairable={false} />)
    expect(screen.queryByTestId('disabled-automation-cause')).not.toBeInTheDocument()
    expect(screen.getByRole('status')).toHaveTextContent('Disabled because a device it uses changed.')
  })

  it('says an operator-disabled automation is also blocked, without inventing a reason for the disable', () => {
    render(<DisabledAutomationNotice automationId={id} reason={null} modelBlocked repairable={false} />)
    expect(screen.getByRole('status')).toHaveTextContent('Disabled, and blocked because a device it uses changed.')
  })

  it('says only that it is disabled when nothing is known about why', () => {
    render(<DisabledAutomationNotice automationId={id} reason={null} repairable={false} />)
    expect(screen.getByRole('status')).toHaveTextContent('This automation is disabled.')
  })

  it('offers no Enable when the disable is not repairable', () => {
    render(<DisabledAutomationNotice automationId={id} reason="device model" repairable={false} />)
    expect(screen.getByText('Disabled because a device it uses changed.')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Enable' })).not.toBeInTheDocument()
  })
})
