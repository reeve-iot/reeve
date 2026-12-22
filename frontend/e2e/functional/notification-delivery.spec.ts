import { test, expect } from '@playwright/test'
import { linearWorkflowDefinition } from '../support/workflow-build'
import { createdWorkflow, newApiContext } from '../support/api'
import {
  clearMailhogMessages,
  getMailhogMessages,
  ensureNotificationsPlugin,
  resetDatabase,
  startWebhookReceiver,
} from '../support/functional-fixtures'

interface WebhookPayload {
  title?: string
  message?: string
  level?: string
}

test.describe('Notification Delivery', () => {
  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    await resetDatabase(api)
    await api.dispose()
  })

  test('should deliver email notification via Mailhog @replicas', async ({ request }) => {
    const api = await newApiContext(request)

    await clearMailhogMessages(api)
    await ensureNotificationsPlugin(api)

    const workflow = await createdWorkflow(await api.post('/api/workflows', {
      data: {
        name: 'Notify Workflow',
        definitionJson: linearWorkflowDefinition([
            { id: 'start', blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} },
            {
              id: 'notify',
              blockTypeId: 'SendNotification',
              position: { x: 200, y: 0 },
              configuration: {
                Title: 'Security Alert',
                Message: 'Motion detected in Living Room',
                Level: 'warning'
              }
            }
          ])
      }
    }), 'create email notification workflow')

    await expect(await api.post(`/api/workflows/${workflow.id}/execute`, { data: {} }), 'execute email notification workflow').toBeOK()

    await expect.poll(async () => {
      const messages = await getMailhogMessages(api)
      return messages.filter(m =>
        m.Content.Headers.Subject[0] === 'Security Alert' &&
        m.Content.Body.includes('Motion detected in Living Room')
      )
    }, { timeout: 10000 }).toHaveLength(1)

    await api.dispose()
  })

  test('should deliver webhook notification', async ({ request }) => {
    const api = await newApiContext(request)
    const receiver = await startWebhookReceiver<WebhookPayload>(api)

    try {
      await ensureNotificationsPlugin(api, {
        WebhookUrl: receiver.url,
        WebhookMethod: 'POST',
      }, 'E2E Webhook Notifications')

      const workflow = await createdWorkflow(await api.post('/api/workflows', {
        data: {
          name: 'Webhook Workflow',
          definitionJson: linearWorkflowDefinition([
              { id: 'start', blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} },
              { id: 'notify', blockTypeId: 'SendNotification', position: { x: 200, y: 0 }, configuration: { Title: 'Webhook Title', Message: 'Webhook Msg' } }
            ])
        }
      }), 'create webhook notification workflow')
      await expect(await api.post(`/api/workflows/${workflow.id}/execute`, { data: {} }), 'execute webhook notification workflow').toBeOK()

      await expect.poll(
        async () => (await receiver.poll()).length,
        { intervals: [200, 500, 1000], timeout: 30000 },
      ).toBeGreaterThan(0)
      expect(receiver.received[0].title).toBe('Webhook Title')
      expect(receiver.received[0].message).toBe('Webhook Msg')
    } finally {
      await receiver.close()
      await api.dispose()
    }
  })
})
