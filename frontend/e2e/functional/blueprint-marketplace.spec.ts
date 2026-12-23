import { createHash } from 'node:crypto'
import { createServer, type ServerResponse } from 'node:http'
import type { AddressInfo } from 'node:net'
import { expect, test, type APIRequestContext } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { HARMLESS_BLOCK, json, newApiContext, normalizeWorkflowDefinition } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

interface BlueprintServer {
  url: string
  close: () => Promise<void>
}

function sendJson(res: ServerResponse, payload: unknown) {
  res.writeHead(200, { 'content-type': 'application/json' })
  res.end(JSON.stringify(payload))
}

function buildMinimalWorkflowExport(name: string): Record<string, unknown> {
  return {
    schemaVersion: '1',
    exportedAtUtc: '2026-05-25T00:00:00Z',
    name,
    description: `Marketplace e2e test: ${name}`,
    definitionJson: JSON.stringify(normalizeWorkflowDefinition({ nodes: [HARMLESS_BLOCK], edges: [] })),
  }
}

async function startBlueprintServer(suffix: string): Promise<BlueprintServer> {
  const blueprintId = `pm-h2-${suffix}`
  const blueprintName = `Marketplace Blueprint ${suffix}`
  const contentJson = JSON.stringify(buildMinimalWorkflowExport(blueprintName))
  const checksum = `sha256:${createHash('sha256').update(contentJson).digest('hex')}`

  const manifestEntry = {
    id: blueprintId,
    name: blueprintName,
    version: '1.0.0',
    file: `blueprints/${blueprintId}.json`,
    checksum,
    tags: ['e2e', 'pm-h2'],
    minPlatformVersion: '1.0.0',
    author: 'E2E',
    description: `End-to-end test blueprint (${suffix}).`,
    category: 'Testing',
  }

  const server = createServer((req, res) => {
    const url = req.url ?? ''
    if (url.endsWith('/main/reeve-blueprints.json')) {
      sendJson(res, { schemaVersion: 1, blueprints: [manifestEntry] })
      return
    }
    if (url.includes(`/main/blueprints/${blueprintId}.json`)) {
      res.writeHead(200, { 'content-type': 'application/json' })
      res.end(contentJson)
      return
    }
    res.writeHead(404)
    res.end()
  })

  await new Promise<void>((resolve) => server.listen(0, '0.0.0.0', resolve))
  const address = server.address() as AddressInfo
  const backendHost =
    process.env.E2E_BLUEPRINT_SERVER_HOST ??
    process.env.E2E_WEBHOOK_RECEIVER_HOST ??
    'host.docker.internal'

  return {
    url: `http://${backendHost}:${address.port}`,
    close: () =>
      new Promise<void>((resolve, reject) =>
        server.close((err) => (err ? reject(err) : resolve())),
      ),
  }
}

async function addAndSyncRepository(api: APIRequestContext, server: BlueprintServer, repoName: string) {
  const repo = await json<{ id: string }>(
    await api.post('/api/blueprints/repositories', {
      data: {
        name: repoName,
        url: 'https://custom-git.example/org/blueprints',
        branch: 'main',
        trustLevel: 'Community',
        rawUrlTemplate: `${server.url}/{branch}/{path}`,
      },
    }),
    'add repository',
  )
  await expect(await api.post(`/api/blueprints/repositories/${repo.id}/sync`), 'sync repository').toBeOK()
  return repo
}

test.describe('Blueprint Marketplace', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run blueprint marketplace e2e tests.')

  test('marketplace page shows blueprint card with name, version and tags after repository sync', async ({
    page,
    request: baseRequest,
  }) => {
    const suffix = `${RUN_ID}-list`
    const server = await startBlueprintServer(suffix)
    const api = await newApiContext(baseRequest)

    try {
      await resetDatabase(api)
      const repo = await addAndSyncRepository(api, server, `Marketplace List Repo ${suffix}`)

      await loginThroughUi(page)
      await page.goto('/app/blueprints/marketplace')

      const card = page
        .locator('[data-testid^="marketplace-blueprint-card"], .MuiCard-root')
        .filter({ hasText: `Marketplace Blueprint ${suffix}` })
        .first()
      await expect(card).toBeVisible({ timeout: 15000 })
      await expect(card).toContainText('1.0.0')
      await expect(card).toContainText(/pm-h2/i)

      void repo
    } finally {
      await server.close()
      await api.dispose()
    }
  })

  test('detail page renders blueprint name, description and workflow graph section', async ({
    page,
    request: baseRequest,
  }) => {
    const suffix = `${RUN_ID}-detail`
    const server = await startBlueprintServer(suffix)
    const api = await newApiContext(baseRequest)

    try {
      await resetDatabase(api)
      const repo = await addAndSyncRepository(api, server, `Marketplace Detail Repo ${suffix}`)
      const blueprintId = `pm-h2-${suffix}`

      await loginThroughUi(page)
      await page.goto(`/app/blueprints/marketplace/${repo.id}/${encodeURIComponent(blueprintId)}`)

      await expect(page.getByRole('heading', { level: 1 })).toContainText(`Marketplace Blueprint ${suffix}`, { timeout: 15000 })
      await expect(page.getByText(`End-to-end test blueprint (${suffix}).`)).toBeVisible()
      await expect(page.getByText('Workflow graph preview')).toBeVisible()
      await expect(page.getByRole('button', { name: /^install$/i })).toBeVisible()
    } finally {
      await server.close()
      await api.dispose()
    }
  })

  test('install dialog opens from detail page, install succeeds and lands on installed page', async ({
    page,
    request: baseRequest,
  }) => {
    const suffix = `${RUN_ID}-install`
    const server = await startBlueprintServer(suffix)
    const api = await newApiContext(baseRequest)

    try {
      await resetDatabase(api)
      const repo = await addAndSyncRepository(api, server, `Marketplace Install Repo ${suffix}`)
      const blueprintId = `pm-h2-${suffix}`

      await loginThroughUi(page)
      await page.goto(`/app/blueprints/marketplace/${repo.id}/${encodeURIComponent(blueprintId)}`)

      await expect(page.getByRole('button', { name: /^install$/i })).toBeVisible({ timeout: 15000 })
      await page.getByRole('button', { name: /^install$/i }).click()

      await expect(page.getByRole('dialog')).toBeVisible()
      await expect(page.getByRole('dialog')).toContainText(/install:/i)

      await page.getByRole('dialog').getByRole('button', { name: /^install$/i }).click()

      await page.waitForURL('**/app/blueprints/installed', { timeout: 15000 })
      await expect(page.getByText(`Marketplace Blueprint ${suffix}`)).toBeVisible()

      const installed = await json<Array<{ blueprintSlug: string; blueprintName: string; installedVersion: string }>>(
        await api.get('/api/blueprints/installed'),
        'list installed blueprints',
      )
      const matched = installed.find((item) => item.blueprintSlug === blueprintId)
      expect(matched, 'installed blueprint should appear in /api/blueprints/installed').toBeDefined()
      expect(matched!.installedVersion).toBe('1.0.0')
    } finally {
      await server.close()
      await api.dispose()
    }
  })
})
