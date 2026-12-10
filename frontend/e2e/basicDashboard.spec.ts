import { randomUUID } from 'node:crypto'
import { expect, request as playwrightRequest, test, type APIRequestContext, type Page } from '@playwright/test'
import { API_BASE_URL, RUN_ID } from './support/env'
import { createRole, createUser, expectStatus, getDevice, json, login, newApiContext, newVirtualDevicesContext } from './support/api'
import {
  createVirtualLight,
  ensureVirtualDevicesPlugin,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from './support/virtual-devices'
import { loginThroughUi, signOut, switchToAdvancedView } from './support/ui'
import { skipWithoutAdminPassword } from './support/prerequisites'

const CANVAS_EDIT_TESTIDS = [
  'container-split-vertical',
  'container-split-horizontal',
  'container-remove',
  'widget-configure-button',
  'widget-delete-button',
] as const

const RESIZE_HANDLE_TESTID = 'dashboard-resize-handle'
const TAB_BAR_TESTID = 'dashboard-tab-bar'
const DASHBOARD_ACTIONS_TESTID = 'dashboard-actions'

interface Principal {
  userName: string
  password: string
}

async function createPrincipal(
  api: APIRequestContext,
  roleName: string,
  userPrefix: string,
  permissionCodes: string[],
  suffix: string,
): Promise<Principal> {
  const role = await createRole(api, `${roleName} ${suffix}`, permissionCodes)
  const userName = `${userPrefix}-${suffix}`
  const password = `E2E-${userPrefix}-${suffix}!`
  await createUser(api, userName, `${roleName} ${suffix}`, password, [role.id])
  return { userName, password }
}

async function newPrincipalApiContext(principal: Principal): Promise<APIRequestContext> {
  const context = await playwrightRequest.newContext({
    baseURL: API_BASE_URL,
    ignoreHTTPSErrors: true,
    extraHTTPHeaders: { 'content-type': 'application/json' },
  })
  await login(context, principal.userName, principal.password)
  return context
}

function textWidget(content: string) {
  return { id: randomUUID(), type: 'text', label: null, content, fontSize: 'medium', fontStyle: 'normal' }
}

function deviceWidget(deviceId: string) {
  return { id: randomUUID(), type: 'device', label: null, deviceId, hiddenCapabilities: [] }
}

function twoChildDefinition(deviceId: string, marker: string) {
  return {
    version: 1,
    rootContainer: {
      id: randomUUID(),
      layout: 'columns',
      sizes: [50, 50],
      children: [
        {
          id: randomUUID(),
          layout: 'leaf',
          sizes: [],
          children: [],
          widgets: [deviceWidget(deviceId), textWidget(marker)],
        },
        {
          id: randomUUID(),
          layout: 'leaf',
          sizes: [],
          children: [],
          widgets: [textWidget('Second pane')],
        },
      ],
      widgets: [],
    },
  }
}

async function switchModeTo(page: Page, segment: 'Basic view' | 'Advanced view'): Promise<void> {
  const target = page.locator(`button[aria-label="${segment}"]`).filter({ visible: true })
  await target.waitFor({ state: 'visible', timeout: 15_000 })
  if ((await target.getAttribute('aria-pressed')) === 'true') return
  await target.dispatchEvent('click')
  await expect(target).toHaveAttribute('aria-pressed', 'true')
}

async function expectTabBarButtons(page: Page, expected: string[], label: string): Promise<void> {
  const buttons = page.getByTestId(TAB_BAR_TESTID).getByRole('button')
  await expect(buttons, `${label}: number of tab-bar buttons`).toHaveCount(expected.length)
  const names: string[] = []
  for (let index = 0; index < expected.length; index += 1) {
    const button = buttons.nth(index)
    const name = (await button.getAttribute('aria-label')) ?? (await button.innerText())
    names.push(name.trim())
  }
  expect(names.sort(), `${label}: tab-bar button names`).toEqual([...expected].sort())
}

test.describe('Basic dashboard (read-only in Basic)', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run the Basic dashboard E2E tests.')

  test("an operator's dashboard loses every edit surface in Basic and a resident sees none of them", async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(300_000)

    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const sourceId = `e2e-basic-dash-light-${suffix}`
    const deviceName = `Basic Dash Light ${suffix}`
    const personalName = `Operator Personal ${suffix}`
    const sharedOneName = `Shared One ${suffix}`
    const sharedTwoName = `Shared Two ${suffix}`
    const personalMarker = `personal-marker-${suffix}`
    const sharedOneMarker = `shared-one-marker-${suffix}`
    const sharedTwoMarker = `shared-two-marker-${suffix}`

    await resetVirtualDevices(virtual)
    const pluginId = await ensureVirtualDevicesPlugin(api, { awaitFreshSession: true })
    await resyncVirtualDevices(api, pluginId)
    await createVirtualLight(virtual, sourceId, deviceName)
    const device = await waitForDeviceBySourceId(api, sourceId)

    const sharedOne = await json<{ id: string }>(
      await api.post('/api/dashboards/shared', {
        data: { name: sharedOneName, definitionJson: JSON.stringify(twoChildDefinition(device.id, sharedOneMarker)) },
      }),
      `create shared dashboard ${sharedOneName}`,
    )
    const sharedTwo = await json<{ id: string }>(
      await api.post('/api/dashboards/shared', {
        data: { name: sharedTwoName, definitionJson: JSON.stringify(twoChildDefinition(device.id, sharedTwoMarker)) },
      }),
      `create shared dashboard ${sharedTwoName}`,
    )

    const operator = await createPrincipal(
      api,
      'E2E Dashboard Operator',
      'e2e-dash-operator',
      ['devices.view', 'devices.control', 'dashboards.view', 'dashboards.edit', 'dashboards.manage'],
      suffix,
    )
    const resident = await createPrincipal(
      api,
      'E2E Dashboard Resident',
      'e2e-dash-resident',
      ['devices.view', 'devices.control', 'dashboards.view'],
      suffix,
    )

    const operatorApi = await newPrincipalApiContext(operator)
    const residentApi = await newPrincipalApiContext(resident)

    await json<{ id: string }>(
      await operatorApi.post('/api/dashboards/personal', {
        data: { name: personalName, definitionJson: JSON.stringify(twoChildDefinition(device.id, personalMarker)) },
      }),
      `create personal dashboard ${personalName}`,
    )
    await expectStatus(
      await operatorApi.post('/api/dashboards/tabs/pin', { data: { sharedDashboardId: sharedOne.id } }),
      204,
      `operator pins ${sharedOneName}`,
    )

    await expectStatus(
      await residentApi.post('/api/dashboards/tabs/pin', { data: { sharedDashboardId: sharedOne.id } }),
      204,
      `resident pins ${sharedOneName}`,
    )
    await expectStatus(
      await residentApi.post('/api/dashboards/tabs/pin', { data: { sharedDashboardId: sharedTwo.id } }),
      204,
      `resident pins ${sharedTwoName}`,
    )

    await loginThroughUi(page, operator.userName, operator.password, { view: 'basic' })
    await page.goto('/app/dashboard', { waitUntil: 'domcontentloaded' })

    const personalTab = page.getByRole('tab', { name: personalName })
    const sharedTab = page.getByRole('tab', { name: sharedOneName })
    await expect(personalTab).toBeVisible()
    await expect(sharedTab).toBeVisible()
    await personalTab.click()
    await expect(page.getByText(personalMarker)).toBeVisible()

    await switchToAdvancedView(page)
    const editDashboard = page.getByRole('button', { name: 'Edit dashboard' })
    await expect(editDashboard).toBeVisible()
    await expect(page.getByTestId(RESIZE_HANDLE_TESTID).first()).toBeAttached()
    await expect(page.getByText('Next steps', { exact: true })).toBeVisible()
    await expectTabBarButtons(
      page,
      ['Browse shared dashboards', `Close ${personalName}`, 'Create personal dashboard', `Unpin ${sharedOneName}`],
      'tab bar buttons (Advanced)',
    )

    await editDashboard.click()
    const save = page.getByRole('button', { name: 'Save', exact: true })
    const publish = page.getByRole('button', { name: /^Publish/ })
    const exitEditing = page.getByRole('button', { name: 'Exit', exact: true })
    const addWidgetButton = page.getByRole('button', { name: 'Add widget' })
    await expect(save).toBeVisible()
    await expect(publish).toBeVisible()
    await expect(exitEditing).toBeVisible()
    await expect(addWidgetButton.first()).toBeVisible()
    for (const testId of CANVAS_EDIT_TESTIDS) {
      await expect(page.getByTestId(testId).first(), `${testId} should be mounted in Advanced edit mode`).toBeAttached()
    }

    await addWidgetButton.first().click()
    const addWidgetDialog = page.getByRole('dialog', { name: 'Add widget' })
    await expect(addWidgetDialog).toBeVisible()

    await page.getByTestId('widget-configure-button').first().dispatchEvent('click')
    const configureDialog = page.locator('div[role="dialog"]').filter({ hasText: 'Configure widget' })
    await expect(
      configureDialog.first(),
      'the dialog must really be open before Basic is asked to unmount it',
    ).toBeVisible()

    await switchModeTo(page, 'Basic view')

    await expect(save, 'Save must be unmounted in Basic').toHaveCount(0)
    await expect(publish, 'Publish must be unmounted in Basic').toHaveCount(0)
    await expect(exitEditing, 'Exit must be unmounted in Basic').toHaveCount(0)
    await expect(
      page.locator('div[role="dialog"]'),
      'BOTH open dialogs must be unmounted in Basic, not merely hidden',
    ).toHaveCount(0)
    await expect(addWidgetButton, 'the container Add Widget button').toHaveCount(0)
    for (const testId of CANVAS_EDIT_TESTIDS) {
      await expect(page.getByTestId(testId), `${testId} must be unmounted in Basic`).toHaveCount(0)
    }
    await expect(page.getByTestId(RESIZE_HANDLE_TESTID), 'the resize handle').toHaveCount(0)
    await expect(page.getByText('Next steps', { exact: true }), 'the onboarding card').toHaveCount(0)
    await expect(page.getByRole('button', { name: 'Dismiss' }), 'the card in full').toHaveCount(0)

    await expect(page.getByTestId(DASHBOARD_ACTIONS_TESTID).getByRole('button'), 'dashboard action buttons (Basic)').toHaveCount(0)

    await expectTabBarButtons(page, ['Browse shared dashboards', `Unpin ${sharedOneName}`], 'tab bar buttons (Basic)')

    await sharedTab.click()
    await expect(page.getByText(sharedOneMarker)).toBeVisible()
    await personalTab.click()
    await expect(page.getByText(personalMarker)).toBeVisible()

    const toggle = page.getByTestId('dashboard-widget-device').first().locator('[data-testid="device-toggle-input"]').first()
    await expect(toggle).toBeEnabled()
    await toggle.click({ force: true })
    await expect
      .poll(async () => (await getDevice(api, device.id)).state.on, {
        message: 'the Basic dashboard widget never reached the device',
        timeout: 30_000,
      })
      .toBe(true)

    await switchModeTo(page, 'Advanced view')
    await expect(
      page.locator('div[role="dialog"]'),
      'the mount guards, not state resets — both dialogs return open',
    ).toHaveCount(2)
    await page.keyboard.press('Escape')
    await page.keyboard.press('Escape')
    await expect(page.locator('div[role="dialog"]')).toHaveCount(0)

    await expect(save).toBeVisible()
    await expect(exitEditing).toBeVisible()
    await expect(addWidgetButton.first()).toBeVisible()
    await expect(page.getByTestId(RESIZE_HANDLE_TESTID).first()).toBeAttached()

    await exitEditing.click()
    await expect(editDashboard, 'Advanced with edit mode off still offers Edit Dashboard').toBeVisible()
    await switchModeTo(page, 'Basic view')
    await expect(editDashboard, 'Edit Dashboard must be unmounted in Basic').toHaveCount(0)
    await expect(page.getByTestId(DASHBOARD_ACTIONS_TESTID).getByRole('button'), 'dashboard action buttons (Basic, edit mode off)').toHaveCount(0)
    await expectTabBarButtons(page, ['Browse shared dashboards', `Unpin ${sharedOneName}`], 'tab bar buttons (Basic, edit mode off)')

    await signOut(page)
    await loginThroughUi(page, resident.userName, resident.password)

    await expect(page.getByRole('button', { name: /^(Basic|Advanced) view$/ })).toHaveCount(0)

    await page.goto('/app/dashboard', { waitUntil: 'domcontentloaded' })

    await expect(page.getByRole('tab', { name: sharedOneName })).toBeVisible()
    await expect(page.getByRole('tab', { name: sharedTwoName })).toBeVisible()

    await expect(page.getByRole('button', { name: 'Edit dashboard' })).toHaveCount(0)
    await expect(page.getByRole('button', { name: 'Create personal dashboard' })).toHaveCount(0)
    await expect(page.getByText('Next steps', { exact: true })).toHaveCount(0)

    await expectTabBarButtons(
      page,
      ['Browse shared dashboards', `Unpin ${sharedOneName}`, `Unpin ${sharedTwoName}`],
      'tab bar buttons (resident, Basic)',
    )

    await expect(page.getByText(sharedOneMarker)).toBeVisible()
    await expect(
      page.getByTestId('dashboard-widget-device').first().locator('[data-testid="device-toggle-input"]').first(),
    ).toBeEnabled()

    await residentApi.dispose()
    await operatorApi.dispose()
    await virtual.dispose()
    await api.dispose()
  })
})
