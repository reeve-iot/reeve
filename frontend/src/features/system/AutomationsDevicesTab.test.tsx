import { screen, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { buildUser, testIds } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { alertPage, statusResponse, wireAlert, wireBox } from '../../test/systemFixtures'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

const OPERATOR = ['automations.manage', 'devices.manage', 'devices.view']
const AUTOMATION_ID = '55555555-5555-4555-8555-555555555555'
const DEVICE_ID = '66666666-6666-4666-8666-666666666666'

beforeAll(async () => {
  seedAdvancedHost()
  serveAlerts({})
  serveStatus([wireBox('automations', 'Ok', 'No items need attention'), wireBox('devices', 'Ok', 'No items need attention')])
  await warmUpRoute(
    { path: '/app/system/automations', user: buildUser(OPERATOR, ['Operator']) },
    async (wait) => within(await screen.findByTestId('box-automations', {}, wait)).findByText('No items need attention', {}, wait),
  )
})

function seedAdvancedHost() {
  useViewModeStore.setState({ mode: 'advanced' })
  queryClient.clear()
  server.use(http.get('/api/users/me/preferences', () => HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } })))
}

beforeEach(seedAdvancedHost)

afterEach(() => {
  resetViewModeStore()
})

function holdOf(reason: string, detail: string | null = null) {
  return { reason, detail, placedAtUtc: '2026-05-01T00:00:00Z' }
}

function automationBody(overrides: Record<string, unknown> = {}) {
  return {
    id: AUTOMATION_ID, name: 'Porch light', description: null, folderId: null, workflowId: testIds.testWorkflow, workflowName: 'Flow',
    isEnabled: false, isDebugMode: false, createdByUserId: testIds.adminUser, createdAtUtc: '2026-05-01T00:00:00Z', updatedAtUtc: '2026-05-01T00:00:00Z',
    inputParametersJson: null, triggers: [], isSwitchedOn: true, holds: [holdOf('device model')], ...overrides,
  }
}

function serveAlerts(byBox: Record<string, Record<string, unknown>[] | 'fail'>) {
  server.use(http.get('/api/alerts', ({ request }) => {
    const items = byBox[new URL(request.url).searchParams.get('boxId') ?? '']
    if (items === 'fail') return HttpResponse.json({ title: 'Down' }, { status: 500 })
    return HttpResponse.json(alertPage(items ?? []))
  }))
}

function serveStatus(boxes: unknown[]) {
  server.use(http.get('/api/system/status', () => HttpResponse.json(statusResponse({ boxes }))))
}

function open(permissions = OPERATOR) {
  return renderApp({ path: '/app/system/automations', user: buildUser(permissions, ['Operator']) })
}

const disabledAlert = () => wireAlert({
  kind: 'automation.disabled', box: 'AutomationsAndDevices', severity: 'Error', lifecycle: 'Event',
  message: "Automation 'Porch light' is on hold: a device it uses changed.", parameters: { automationId: AUTOMATION_ID },
  fixRoute: `/app/automations/${AUTOMATION_ID}`,
})

describe('Automations & devices tab', () => {
  it('reads one line per box when nothing is broken', async () => {
    serveAlerts({})
    serveStatus([wireBox('automations', 'Ok', 'No items need attention'), wireBox('devices', 'Ok', 'No items need attention')])

    await open()

    expect(await within(await screen.findByTestId('box-automations')).findByText('No items need attention')).toBeInTheDocument()
    expect(within(screen.getByTestId('box-devices')).getByText('No items need attention')).toBeInTheDocument()
    expect(screen.queryByTestId(/^alert-item-/)).not.toBeInTheDocument()
  })

  it('lists a held automation with its reason and what to repair, linked to its editor, with no Enable', async () => {
    serveAlerts({ automations: [disabledAlert()] })
    serveStatus([wireBox('automations', 'Attention', '1 item needs attention')])
    server.use(http.get(`/api/automations/${AUTOMATION_ID}`, () => HttpResponse.json(automationBody())))

    await open()

    expect(await screen.findByText("Automation 'Porch light' is on hold: a device it uses changed.")).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Fix' })).toHaveAttribute('href', `/app/automations/${AUTOMATION_ID}`)
    expect(await screen.findByText('On hold because a device it uses changed.')).toBeInTheDocument()
    expect(screen.getByText(/wait until the device offers the old feature again/)).toBeInTheDocument()
    expect(screen.getByText('It starts by itself once nothing holds it.')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Enable' })).not.toBeInTheDocument()
  })

  it('names the device and the missing feature under the reason', async () => {
    const cause = "Channel 3 (Kitchen light) of device 'Hallway' is no longer declared."
    serveAlerts({ automations: [disabledAlert()] })
    serveStatus([wireBox('automations', 'Attention', '1 item needs attention')])
    server.use(http.get(`/api/automations/${AUTOMATION_ID}`, () => HttpResponse.json(automationBody({ holds: [holdOf('device model', cause)] }))))

    await open()

    expect(await screen.findByText(cause)).toBeInTheDocument()
  })

  it('lists a device with its Error findings linked to their editors and its Warnings as a count', async () => {
    const alert = wireAlert({
      kind: 'device.dependencies_broken', box: 'AutomationsAndDevices', severity: 'Error',
      message: "'Hall sensor' was replaced by 'Hall sensor 2'; 2 objects still refer to it.", parameters: { deviceId: DEVICE_ID },
      fixRoute: `/app/devices/${DEVICE_ID}`,
    })
    serveAlerts({ devices: [alert] })
    serveStatus([wireBox('devices', 'Attention', '1 item needs attention')])
    const finding = (id: string, objectType: string, objectId: string, severity: string, message: string, objectName: string) => ({
      id, deviceId: DEVICE_ID, objectType, objectId, reference: 'motion', code: 'feature.missing', message, severity,
      modelEventId: null, createdAtUtc: '2026-05-22T10:00:00Z', clearedAtUtc: null, objectName,
    })
    server.use(http.get(`/api/devices/${DEVICE_ID}/model-findings`, () => HttpResponse.json([
      finding('77777777-7777-4777-8777-777777777771', 'automation', AUTOMATION_ID, 'Error', "Channel 2 of device 'Hall sensor' is no longer declared.", 'Porch light'),
      finding('77777777-7777-4777-8777-777777777772', 'scene', '88888888-8888-4888-8888-888888888888', 'Warning', 'Scene uses a removed feature.', 'Movie night'),
    ])))

    await open()

    expect(await screen.findByText(/was replaced by 'Hall sensor 2'/)).toBeInTheDocument()
    const objects = await screen.findByRole('region', { name: 'Objects that refer to missing features' })
    expect(within(objects).getByRole('link', { name: 'Porch light' })).toHaveAttribute('href', `/app/automations?edit=${AUTOMATION_ID}`)
    expect(within(objects).getByText(/Channel 2 of device 'Hall sensor' is no longer declared/)).toBeInTheDocument()
    expect(within(objects).getByText('1 warning')).toBeInTheDocument()
    expect(within(objects).queryByText('Scene uses a removed feature.')).not.toBeInTheDocument()
  })

  it('renders only the boxes the server sends', async () => {
    serveAlerts({})
    serveStatus([wireBox('automations', 'Ok', 'No items need attention')])

    await open(['automations.manage'])

    await screen.findByTestId('box-automations')
    expect(screen.queryByTestId('box-devices')).not.toBeInTheDocument()
  })

  it('shows an error, not a missing reason, when the automation cannot be read', async () => {
    serveAlerts({ automations: [disabledAlert()] })
    serveStatus([wireBox('automations', 'Attention', '1 item needs attention')])
    server.use(http.get(`/api/automations/${AUTOMATION_ID}`, () => HttpResponse.json({ title: 'Down' }, { status: 500 })))

    await open()

    expect(await screen.findByText(/The automation could not be loaded/)).toBeInTheDocument()
    expect(screen.queryByText(/On hold because/)).not.toBeInTheDocument()
  })

  it('shows an error, not a missing object list, when the device findings cannot be read', async () => {
    const alert = wireAlert({ kind: 'device.dependencies_broken', box: 'AutomationsAndDevices', message: "3 objects refer to features 'Hall sensor' no longer has.", parameters: { deviceId: DEVICE_ID } })
    serveAlerts({ devices: [alert] })
    serveStatus([wireBox('devices', 'Attention', '1 item needs attention')])
    server.use(http.get(`/api/devices/${DEVICE_ID}/model-findings`, () => HttpResponse.json({ title: 'Down' }, { status: 500 })))

    await open()

    expect(await screen.findByText(/The findings could not be loaded/)).toBeInTheDocument()
  })

  it('shows an error, not an empty list, when the alerts cannot be read', async () => {
    serveAlerts({ automations: 'fail' })
    serveStatus([wireBox('automations', 'Attention', '1 item needs attention')])

    await open()

    expect(await screen.findByText(/The alerts could not be loaded/)).toBeInTheDocument()
    expect(screen.queryByTestId(/^alert-item-/)).not.toBeInTheDocument()
  })

  it('shows an error when the status cannot be read', async () => {
    serveAlerts({})
    server.use(http.get('/api/system/status', () => HttpResponse.json({ title: 'Down' }, { status: 500 })))

    await open()

    expect(await screen.findByText(/System status could not be loaded/)).toBeInTheDocument()
    expect(screen.queryByTestId('box-automations')).not.toBeInTheDocument()
    expect(screen.getAllByText(/could not be loaded/)).toHaveLength(1)
  })
})
