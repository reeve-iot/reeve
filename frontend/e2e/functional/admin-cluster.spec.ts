import { expect, test } from '@playwright/test'
import { json, newApiContext } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

interface ClusterReplica {
  replicaId: string
  answered: boolean
}

interface StatusResponse {
  boxes: Array<{ id: string; detail?: { replicas?: ClusterReplica[] } }>
}

test.describe('System status · Cluster', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run admin cluster e2e tests.')

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test('lists the replicas the status API reports and offers Restart on one that answers', async ({ page, request }) => {
    const api = await newApiContext(request)
    try {
      const status = await json<StatusResponse>(await api.get('/api/system/status'), 'fetch system status')
      const replicas = status.boxes.find((box) => box.id === 'cluster')?.detail?.replicas ?? []
      expect(replicas.length).toBeGreaterThan(0)

      await loginThroughUi(page)
      await page.goto('/app/system/cluster')

      for (const replica of replicas) {
        await expect(page.getByTestId(`replica-${replica.replicaId}`)).toBeVisible({ timeout: 10_000 })
      }
      const answering = replicas.find((replica) => replica.answered)
      expect(answering).toBeDefined()
      const card = page.getByTestId(`replica-${answering?.replicaId}`)
      await expect(card.getByRole('button', { name: 'Restart' })).toBeEnabled()
      await expect(page.getByTestId('restart-acknowledged')).toHaveCount(0)
    } finally {
      await api.dispose()
    }
  })

  test('the logs of a replica are read when they are opened', async ({ page }) => {
    await loginThroughUi(page)
    await page.goto('/app/system/cluster')

    await page.getByRole('button', { name: 'Logs' }).first().click()

    await expect(page.getByTestId('cluster-logs-lines')).toBeVisible({ timeout: 10_000 })
    await expect(page.getByTestId('cluster-logs-error')).toHaveCount(0)
  })
})
