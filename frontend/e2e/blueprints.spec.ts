import { createHash } from 'node:crypto'
import { createServer, type Server, type ServerResponse } from 'node:http'
import type { AddressInfo } from 'node:net'
import { expect, test, type APIRequestContext } from '@playwright/test'
import { RUN_ID } from './support/env'
import { expectStatus, HARMLESS_BLOCK, json, newApiContext, normalizeWorkflowDefinition } from './support/api'
import { loginThroughUi, openBlueprintDetails, switchToAdvancedView } from './support/ui'
import { resetDatabase } from './support/seed'
import { skipWithoutAdminPassword } from './support/prerequisites'

interface BlueprintServer {
  url: string
  setBlueprint: (definition: Record<string, unknown>, manifest?: Partial<ManifestEntry>) => void
  close: () => Promise<void>
}

interface ManifestEntry {
  id: string
  name: string
  version: string
  file: string
  checksum: string
  tags: string[]
  minPlatformVersion: string
  author: string
  description: string
}

test.describe('Blueprints', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run blueprint E2E tests.')

  test('List available blueprints from synced repository', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-blueprint-list`
    const server = await startBlueprintServer(suffix, workflowExport(`Catalog Blueprint ${suffix}`))

    try {
      await resetDatabase(api)
      const repo = await addAndSyncRepository(api, server, `Blueprint Repo ${suffix}`)

      const blueprints = await json<Array<{ blueprintId: string; repositoryId: string; name: string }>>(
        await api.get('/api/blueprints'),
        'list blueprints',
      )
      expect(blueprints).toContainEqual(expect.objectContaining({
        blueprintId: `e2e-blueprint-${suffix}`,
        repositoryId: repo.id,
        name: `Blueprint ${suffix}`,
      }))

      await loginThroughUi(page)
      await switchToAdvancedView(page)
      await page.getByRole('link', { name: 'Blueprints' }).click()
      await expect(page.getByText(`Blueprint ${suffix}`)).toBeVisible()
      await expect(page.getByText(`Blueprint Repo ${suffix}`)).toBeVisible()
    } finally {
      await server.close()
      await api.dispose()
    }
  })

  test('Install blueprint imports workflow and marks it installed', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-blueprint-install`
    const server = await startBlueprintServer(suffix, workflowExport(`Install Blueprint ${suffix}`))

    try {
      await resetDatabase(api)
      const repo = await addAndSyncRepository(api, server, `Install Repo ${suffix}`)

      const installResponse = await json<{ workflowId: string; workflowName: string }>(
        await api.post(`/api/blueprints/${repo.id}/e2e-blueprint-${suffix}/install-with-inputs`, {
          data: { version: '', newName: `Installed Workflow ${suffix}` },
        }),
        'install blueprint',
      )
      expect(installResponse.workflowName).toBe(`Installed Workflow ${suffix}`)

      const workflow = await json<{ id: string; name: string }>(
        await api.get(`/api/workflows/${installResponse.workflowId}`),
        'get installed workflow',
      )
      expect(workflow.name).toBe(`Installed Workflow ${suffix}`)

      await loginThroughUi(page)
      await switchToAdvancedView(page)
      await page.getByRole('link', { name: 'Blueprints' }).click()
      await openBlueprintDetails(page, `Blueprint ${suffix}`)
      const details = page.getByLabel('Blueprint details')
      await expect(details.getByRole('heading', { name: `Blueprint ${suffix}` })).toBeVisible()
      await expect(details.getByText('v1.0.0', { exact: true })).toBeVisible()
    } finally {
      await server.close()
      await api.dispose()
    }
  })

  test('Community blueprint with a script block needs approval, then is refused naming the missing block', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-blueprint-approval`
    const server = await startBlueprintServer(
      suffix,
      workflowExport(`Script Blueprint ${suffix}`, [
        {
          id: 'script-node',
          blockTypeId: 'CSharpScript',
          position: { x: 80, y: 100 },
          configuration: { Code: 'Output["ok"] = true;' },
        },
      ]),
      { name: `Script Blueprint ${suffix}`, description: 'Contains a C# script node.' },
    )

    try {
      await resetDatabase(api)
      const repo = await addAndSyncRepository(api, server, `Approval Repo ${suffix}`, 'Community')
      const installPath = `/api/blueprints/${repo.id}/e2e-blueprint-${suffix}/install-with-inputs`

      const unapproved = await api.post(installPath, {
        data: { version: '', newName: `Unapproved Script Workflow ${suffix}` },
      })
      await expectStatus(unapproved, 403, 'install community script blueprint without approval')
      expect(await unapproved.json()).toMatchObject({ errorCode: 'script_approval_required', scriptNodeIds: ['script-node'] })

      const approved = await api.post(installPath, {
        data: { version: '', newName: `Approved Script Workflow ${suffix}`, approveScripts: true },
      })
      await expectStatus(approved, 400, 'install community script blueprint with approval but no script block installed')
      expect(await approved.text()).toContain('missing block types: CSharpScript')

      const workflows = await json<Array<{ name: string }>>(await api.get('/api/workflows'), 'list workflows')
      expect(workflows.filter(workflow => workflow.name.includes(suffix))).toEqual([])

      await loginThroughUi(page)
      await switchToAdvancedView(page)
      await page.getByRole('link', { name: 'Blueprints' }).click()
      await openBlueprintDetails(page, `Script Blueprint ${suffix}`)
      await expect(page.getByText(/contains custom script nodes/i)).toBeVisible()
    } finally {
      await server.close()
      await api.dispose()
    }
  })

  test('Update blueprint is reported when synced version is newer', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-blueprint-update`
    const server = await startBlueprintServer(suffix, workflowExport(`Update Blueprint ${suffix}`))

    try {
      await resetDatabase(api)
      const repo = await addAndSyncRepository(api, server, `Update Repo ${suffix}`)
      await json(
        await api.post(`/api/blueprints/${repo.id}/e2e-blueprint-${suffix}/install-with-inputs`, {
          data: { version: '', newName: `Installed v1 ${suffix}` },
        }),
        'install v1 blueprint',
      )

      server.setBlueprint(workflowExport(`Update Blueprint ${suffix}`, undefined, '2'), { version: '2.0.0' })
      await expect(await api.post(`/api/blueprints/repositories/${repo.id}/sync`), 'sync v2 blueprint').toBeOK()

      const updates = await json<Array<{ blueprintId: string; latestVersion: string; installedVersion: string }>>(
        await api.get('/api/blueprints/updates'),
        'get blueprint updates',
      )
      expect(updates).toContainEqual(expect.objectContaining({
        blueprintId: `e2e-blueprint-${suffix}`,
        installedVersion: '1.0.0',
        latestVersion: '2.0.0',
      }))

      await loginThroughUi(page)
      await switchToAdvancedView(page)
      await page.getByRole('link', { name: 'Blueprints' }).click()
      await expect(page.getByText('Update available')).toBeVisible()
    } finally {
      await server.close()
      await api.dispose()
    }
  })

  test('Deleting a repository keeps its installed blueprints, marked as having left the catalogue', async ({ request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-blueprint-left-catalogue`
    const blueprintId = `e2e-blueprint-${suffix}`
    const server = await startBlueprintServer(suffix, workflowExport(`Left Catalogue Blueprint ${suffix}`))

    try {
      await resetDatabase(api)
      const repo = await addAndSyncRepository(api, server, `Removed Repo ${suffix}`)
      const installed = await json<{ workflowId: string }>(
        await api.post(`/api/blueprints/${repo.id}/${blueprintId}/install-with-inputs`, {
          data: { version: '', newName: `Kept Workflow ${suffix}` },
        }),
        'install blueprint',
      )

      await expectStatus(await api.delete(`/api/blueprints/repositories/${repo.id}`), 204, 'delete repository')

      const workflow = await json<{ id: string; name: string }>(
        await api.get(`/api/workflows/${installed.workflowId}`),
        'get workflow of the installation that outlived its repository',
      )
      expect(workflow.name).toBe(`Kept Workflow ${suffix}`)

      const listed = await json<Array<{ repositoryId: string; blueprintSlug: string; leftCatalogue: boolean }>>(
        await api.get('/api/blueprints/installed'),
        'list installed blueprints',
      )
      expect(listed.find((entry) => entry.repositoryId === repo.id && entry.blueprintSlug === blueprintId)).toMatchObject({
        leftCatalogue: true,
      })

      const installations = await json<Array<{ id: string; repositoryId: string; blueprintId: string }>>(
        await api.get('/api/blueprint-installations'),
        'list blueprint installations',
      )
      const installation = installations.find((entry) => entry.repositoryId === repo.id && entry.blueprintId === blueprintId)
      expect(installation, 'the installation outlives its repository').toBeDefined()

      await expectStatus(
        await api.post(`/api/blueprint-installations/${installation!.id}/update`),
        404,
        'update an installation whose blueprint left the catalogue',
      )
      await expectStatus(
        await api.delete(`/api/blueprints/installations/${installation!.id}`),
        204,
        'uninstall an installation whose blueprint left the catalogue',
      )
    } finally {
      await server.close()
      await api.dispose()
    }
  })
})

async function addAndSyncRepository(
  api: APIRequestContext,
  server: BlueprintServer,
  name: string,
  trustLevel: 'Verified' | 'Community' = 'Verified',
) {
  const repo = await json<{ id: string; name: string }>(
    await api.post('/api/blueprints/repositories', {
      data: {
        name,
        url: 'https://custom-git.example/org/blueprints',
        branch: 'main',
        trustLevel,
        rawUrlTemplate: `${server.url}/{branch}/{path}`,
      },
    }),
    `add repository ${name}`,
  )

  await expect(await api.post(`/api/blueprints/repositories/${repo.id}/sync`), `sync repository ${name}`).toBeOK()
  return repo
}

async function startBlueprintServer(
  suffix: string,
  initialDefinition: Record<string, unknown>,
  manifestOverrides: Partial<ManifestEntry> = {},
): Promise<BlueprintServer> {
  let blueprintJson = JSON.stringify(initialDefinition)
  let manifestEntry = buildManifestEntry(suffix, blueprintJson, manifestOverrides)

  const server = createServer((req, res) => {
    const url = req.url ?? ''
    if (url.endsWith('/main/reeve-blueprints.json')) {
      sendJson(res, { schemaVersion: 1, blueprints: [manifestEntry] })
      return
    }

    if (url.endsWith('/main/blueprints/e2e.json')) {
      sendJson(res, JSON.parse(blueprintJson))
      return
    }

    res.writeHead(404)
    res.end()
  })

  await new Promise<void>((resolve) => server.listen(0, '0.0.0.0', resolve))
  const address = server.address() as AddressInfo
  const backendHost = process.env.E2E_BLUEPRINT_SERVER_HOST ?? process.env.E2E_WEBHOOK_RECEIVER_HOST ?? 'host.docker.internal'

  return {
    url: `http://${backendHost}:${address.port}`,
    setBlueprint(definition, manifest = {}) {
      blueprintJson = JSON.stringify(definition)
      manifestEntry = buildManifestEntry(suffix, blueprintJson, manifest)
    },
    close: () => closeServer(server),
  }
}

function buildManifestEntry(suffix: string, blueprintJson: string, overrides: Partial<ManifestEntry>): ManifestEntry {
  return {
    id: `e2e-blueprint-${suffix}`,
    name: `Blueprint ${suffix}`,
    version: '1.0.0',
    file: 'blueprints/e2e.json',
    checksum: `sha256:${createHash('sha256').update(blueprintJson).digest('hex')}`,
    tags: ['e2e'],
    minPlatformVersion: '1.0.0',
    author: 'E2E',
    description: 'E2E blueprint served by the Playwright test process.',
    ...overrides,
  }
}

function workflowExport(name: string, nodes: Array<Record<string, unknown>> = [HARMLESS_BLOCK], contentRevision = '1') {
  return {
    schemaVersion: '1',
    exportedAtUtc: '2026-05-13T00:00:00Z',
    name,
    description: `E2E blueprint workflow, content revision ${contentRevision}`,
    definitionJson: JSON.stringify(normalizeWorkflowDefinition({ nodes, edges: [] })),
    inputParametersJson: null,
    outputParametersJson: null,
  }
}

function sendJson(res: ServerResponse, payload: unknown) {
  res.writeHead(200, { 'content-type': 'application/json' })
  res.end(JSON.stringify(payload))
}

async function closeServer(server: Server) {
  await new Promise<void>((resolve, reject) => {
    server.close((error) => error ? reject(error) : resolve())
  })
}
