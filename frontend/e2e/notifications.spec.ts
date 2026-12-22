import { expect, test, type APIRequestContext, type Page } from '@playwright/test'
import { RUN_ID } from './support/env'
import { createAutomation, createWorkflow, json, newApiContext, newVirtualDevicesContext, waitFor } from './support/api'
import { loginThroughUi, submitNewPluginInstanceForm } from './support/ui'
import { resetDatabase } from './support/seed'
import {
  clearMailhogMessages,
  defaultEmailNotificationConfig,
  ensureNotificationsPlugin,
  getMailhogMessages,
  startWebhookReceiver,
} from './support/functional-fixtures'
import { createVirtualDevice, ensureVirtualDevicesPlugin, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId } from './support/virtual-devices'
import { skipWithoutAdminPassword } from './support/prerequisites'

test.describe('Notifications', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run notification E2E tests.')

  test('Configure FCM push notifications', async ({ page, request: baseRequest }, testInfo) => {
    const api = await resetAndLogin(page, baseRequest)

    try {
      await openNotificationsPluginForm(page)
      await page.getByLabel('Display name').fill(`E2E FCM Notifications ${RUN_ID}-${testInfo.retry}`)
      await page.getByLabel('FCM Service Account JSON').fill(JSON.stringify({
        type: 'service_account',
        project_id: 'reeve-e2e',
        client_email: 'e2e@example.iam.gserviceaccount.com',
      }, null, 2))
      await submitNewPluginInstanceForm(page)

      await expect(page.getByRole('group', { name: `Plugin instance E2E FCM Notifications ${RUN_ID}-${testInfo.retry}` })).toBeVisible()
    } finally {
      await api.dispose()
    }
  })

  test('Configure email notifications and send through Mailhog @replicas', async ({ page, request: baseRequest }, testInfo) => {
    const api = await resetAndLogin(page, baseRequest)
    await clearMailhogMessages(api)

    try {
      const config = defaultEmailNotificationConfig()
      const displayName = `E2E Email Notifications ${RUN_ID}-${testInfo.retry}`

      await openNotificationsPluginForm(page)
      await page.getByLabel('Display name').fill(displayName)
      await page.getByLabel('SMTP Host').fill(config.SmtpHost)
      await page.getByLabel('SMTP Port').fill(config.SmtpPort)
      await page.getByRole('combobox', { name: /SMTP security/ }).click()
      await page.getByRole('option', { name: 'No encryption', exact: true }).click()
      await page.getByLabel('From Email').fill(config.SmtpFrom)
      await page.getByLabel('To Email').fill(config.SmtpTo)
      await submitNewPluginInstanceForm(page)

      const instance = page.getByRole('group', { name: `Plugin instance ${displayName}` })
      await expect(instance).toBeVisible()
      await instance.getByRole('button', { name: 'Send test' }).click()
      await expect(instance.getByText(/Test sent:/)).toBeVisible()

      await expect.poll(async () => {
        const messages = await getMailhogMessages(api)
        return messages.some(message =>
          message.Content.Headers.Subject?.[0] === 'Test Notification'
          && message.Content.Body.includes('This is a test message from Reeve.'))
      }, { timeout: 10000 }).toBe(true)
    } finally {
      await api.dispose()
    }
  })

  test('Send test notification to deterministic webhook receiver', async ({ page, request: baseRequest }, testInfo) => {
    const api = await resetAndLogin(page, baseRequest)
    const receiver = await startWebhookReceiver<{ title?: string; message?: string; level?: string }>(api)

    try {
      const displayName = `E2E Webhook Notifications ${RUN_ID}-${testInfo.retry}`

      await openNotificationsPluginForm(page)
      await page.getByLabel('Display name').fill(displayName)
      await page.getByLabel('Webhook URL').fill(receiver.url)
      await page.getByLabel('Webhook Method').fill('POST')
      await submitNewPluginInstanceForm(page)

      const instance = page.getByRole('group', { name: `Plugin instance ${displayName}` })
      await expect(instance).toBeVisible()
      await instance.getByRole('button', { name: 'Send test' }).click()

      await expect.poll(
        async () => (await receiver.poll()).length,
        { intervals: [200, 500, 1000], timeout: 30000 },
      ).toBeGreaterThan(0)
      expect(receiver.received[0]).toMatchObject({
        title: 'Test Notification',
        message: 'This is a test message from Reeve.',
        level: 'info',
      })
    } finally {
      await receiver.close()
      await api.dispose()
    }
  })

  test('Notification block is available in workflow automations @replicas', async ({ page, request: baseRequest }, testInfo) => {
    const api = await resetAndLogin(page, baseRequest)

    try {
      await page.goto('/app/workflows')
      await page.getByTestId('create-workflow-button').click()
      await page.getByLabel('Workflow name').fill(`E2E Notification Workflow ${RUN_ID}-${testInfo.retry}`)
      await page.getByRole('dialog').getByRole('button', { name: 'Create workflow' }).click()

      await expect(page.getByText('Block Palette')).toBeVisible()
      await page.getByLabel('Search blocks').fill('notification')
      await page.getByRole('button', { name: 'Communication' }).click()
      const sendNotification = page.getByTestId('workflow-block-SendNotification')
      await expect(sendNotification).toBeVisible()
      await expect(sendNotification.getByText('Send Notification')).toBeVisible()
    } finally {
      await api.dispose()
    }
  })

  test('Notification workflow block sends when automation trigger fires', async ({ request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const receiver = await startWebhookReceiver<{ title?: string; message?: string; level?: string }>(api)
    const suffix = `${RUN_ID}-${testInfo.retry}-notification-trigger`

    try {
      await resetDatabase(api)
      await resetVirtualDevices(virtual)
      await ensureNotificationsPlugin(api, { WebhookUrl: receiver.url, WebhookMethod: 'POST' }, `E2E Trigger Notifications ${suffix}`)

      const sourceId = `e2e-notification-motion-${suffix}`
      await createVirtualDevice(virtual, sourceId, `Notification Motion ${suffix}`, 'Sensor', { motion: false, battery: 100 })
      const pluginId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginId)
      const device = await waitForDeviceBySourceId(api, sourceId)

      const workflow = await createWorkflow(api, `Notify on Motion ${suffix}`, 'E2E notification trigger workflow', {
        nodes: [
          {
            id: 'send-notification',
            blockTypeId: 'SendNotification',
            position: { x: 100, y: 100 },
            configuration: {
              Title: `Motion Alert ${suffix}`,
              Message: `Motion detected by ${sourceId}`,
              Level: 'warning',
            },
          },
        ],
        edges: [],
      })
      const automation = await createAutomation(api, `Notify Automation ${suffix}`, 'E2E notification trigger automation', workflow.id, [
        {
          triggerTypeId: 'StateChange',
          configurationJson: JSON.stringify({ deviceId: device.id, canonicalCapabilityKey: 'sensor.motionDetected', toValue: 'true' }),
        },
      ])

      await waitFor('notification webhook delivery from automation trigger', async () => {
        await receiver.poll()
        const found = receiver.received.find((payload) => payload.title === `Motion Alert ${suffix}`)
        if (found) return found

        await virtual.patch(`/api/devices/${sourceId}/state`, { data: { motion: false } })
        await virtual.patch(`/api/devices/${sourceId}/state`, { data: { motion: true } })

        return null
      }, 90_000, 750)
      expect(receiver.received).toContainEqual(expect.objectContaining({
        title: `Motion Alert ${suffix}`,
        message: `Motion detected by ${sourceId}`,
        level: 'warning',
      }))

      const executions = await json<{ items: unknown[] }>(
        await api.get(`/api/automations/${automation.id}/executions`),
        'get notification automation executions',
      )
      expect(executions.items.length).toBeGreaterThan(0)
    } finally {
      await receiver.close()
      await virtual.dispose()
      await api.dispose()
    }
  })
})

async function resetAndLogin(page: Page, baseRequest: unknown): Promise<APIRequestContext> {
  const api = await newApiContext(baseRequest)
  await resetDatabase(api)
  await loginThroughUi(page)
  return api
}

async function openNotificationsPluginForm(page: Page) {
  await page.goto('/app/admin/plugins')
  await page.getByRole('tab', { name: 'Available plugins' }).click()
  const notificationsType = page.getByRole('group', { name: 'Plugin type Notifications (Webhook, Email, FCM)' })
  await expect(notificationsType).toBeVisible()
  await notificationsType.getByRole('button', { name: 'Add instance' }).click()
  await expect(page.getByLabel('Display name')).toBeVisible()
}
