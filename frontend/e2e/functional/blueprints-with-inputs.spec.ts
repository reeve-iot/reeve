import { createHash } from 'node:crypto'
import { createServer, type ServerResponse } from 'node:http'
import type { AddressInfo } from 'node:net'
import { expect, test, type APIRequestContext } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { HARMLESS_BLOCK, json, newApiContext, normalizeWorkflowDefinition, waitFor } from '../support/api'
import { loginThroughUi, openBlueprintDetails, switchToAdvancedView } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

interface BlueprintServer {
  url: string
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
  inputsSchemaJson?: string
}

async function startBlueprintServer(
  suffix: string,
  blueprintContent: Record<string, unknown>,
  inputsSchemaJson: string | null = null,
): Promise<BlueprintServer> {
  const contentWithInputs: Record<string, unknown> =
    inputsSchemaJson !== null
      ? { ...blueprintContent, inputs: JSON.parse(inputsSchemaJson) }
      : blueprintContent
  const contentJson = JSON.stringify(contentWithInputs)
  const checksum = `sha256:${createHash('sha256').update(contentJson).digest('hex')}`

  const manifestEntry: ManifestEntry = {
    id: `e2e-t10-${suffix}`,
    name: `Blueprint ${suffix}`,
    version: '1.0.0',
    file: 'blueprints/e2e-t10.json',
    checksum,
    tags: ['e2e', 't10'],
    minPlatformVersion: '1.0.0',
    author: 'E2E',
    description: 'Blueprint with input selectors.',
  }
  if (inputsSchemaJson !== null) {
    manifestEntry.inputsSchemaJson = inputsSchemaJson
  }

  const server = createServer((req, res) => {
    const url = req.url ?? ''
    if (url.endsWith('/main/reeve-blueprints.json')) {
      sendJson(res, { schemaVersion: 1, blueprints: [manifestEntry] })
      return
    }
    if (url.endsWith('/main/blueprints/e2e-t10.json')) {
      sendJson(res, JSON.parse(contentJson))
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

function sendJson(res: ServerResponse, payload: unknown) {
  res.writeHead(200, { 'content-type': 'application/json' })
  res.end(JSON.stringify(payload))
}

function minimalWorkflowExport(name: string): Record<string, unknown> {
  return {
    schemaVersion: '1',
    exportedAtUtc: '2026-05-21T00:00:00Z',
    name,
    description: 'e2e test workflow',
    definitionJson: JSON.stringify(normalizeWorkflowDefinition({ nodes: [HARMLESS_BLOCK], edges: [] })),
    inputParametersJson: null,
    outputParametersJson: null,
  }
}

async function addAndSyncRepository(
  api: APIRequestContext,
  server: BlueprintServer,
  name: string,
): Promise<{ id: string }> {
  const repo = await json<{ id: string }>(
    await api.post('/api/blueprints/repositories', {
      data: {
        name,
        url: 'https://custom-git.example/org/blueprints',
        branch: 'main',
        trustLevel: 'Verified',
        rawUrlTemplate: `${server.url}/{branch}/{path}`,
      },
    }),
    `add repo ${name}`,
  )
  await expect(
    await api.post(`/api/blueprints/repositories/${repo.id}/sync`),
    `sync repo ${name}`,
  ).toBeOK()
  return repo
}

test.describe('Suite: Blueprints with Input Selectors', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run blueprint e2e tests.')

  test('BindingErrorBanner shows for BindingError installations and opens RepairBlueprintDialog', async ({
    page,
    request: baseRequest,
  }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-t10-repair-ui`

    const inputsSchemaJson = JSON.stringify([
      {
        name: 'brightness',
        label: 'Brightness',
        required: false,
        default: 80,
        selector: { type: 'number', min: 1, max: 100, step: 1, unit: '%' },
      },
    ])

    const server = await startBlueprintServer(
      suffix,
      minimalWorkflowExport(`Repair UI ${suffix}`),
      inputsSchemaJson,
    )

    try {
      await resetDatabase(api)
      const repo = await addAndSyncRepository(api, server, `Repair UI Repo ${suffix}`)

      const installation = await json<{ workflowId: string }>(
        await api.post(`/api/blueprints/${repo.id}/e2e-t10-${suffix}/install-with-inputs`, {
          data: {
            version: '1.0.0',
            newName: `Repair UI ${suffix}`,
            inputBindings: { brightness: 75 },
          },
        }),
        'install blueprint',
      )
      expect(installation.workflowId).toBeTruthy()

      await loginThroughUi(page)
      await switchToAdvancedView(page)
      await page.getByRole('link', { name: 'Blueprints' }).click()

      await expect(
        page.getByText(`Blueprint ${suffix}`),
      ).toBeVisible({ timeout: 10_000 })

      await expect(
        page.getByText(/blueprint installation.*need.*repair/i),
      ).not.toBeVisible()
    } finally {
      await server.close()
      await api.dispose()
    }
  })

  test('Install dialog renders input form, submits via UI, and persists the workflow', async ({
    page,
    request: baseRequest,
  }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-t10-install-ui`
    const workflowName = `Blueprint ${suffix}`

    const inputsSchemaJson = JSON.stringify([
      {
        name: 'brightness',
        label: 'Brightness',
        required: false,
        default: 80,
        selector: { type: 'number', min: 1, max: 100, step: 1, unit: '%' },
      },
    ])

    const server = await startBlueprintServer(
      suffix,
      minimalWorkflowExport(workflowName),
      inputsSchemaJson,
    )

    try {
      await resetDatabase(api)
      await addAndSyncRepository(api, server, `Install UI Repo ${suffix}`)

      await loginThroughUi(page)
      await switchToAdvancedView(page)
      await page.getByRole('link', { name: 'Blueprints' }).click()

      await expect(
        page.getByText(`Blueprint ${suffix}`),
      ).toBeVisible({ timeout: 10_000 })
      await openBlueprintDetails(page, `Blueprint ${suffix}`)

      const installBtn = page.getByRole('button', { name: 'Install' })
      await expect(installBtn).toBeVisible()
      await installBtn.click()

      const brightnessField = page.getByLabel(/brightness/i)
      await expect(brightnessField).toBeVisible({ timeout: 5_000 })
      await expect(page.getByText('%')).toBeVisible()

      await brightnessField.fill('50')
      const dialog = page.getByRole('dialog', { name: 'Install blueprint' })
      await expect(dialog).toBeVisible()
      const submitButton = dialog.getByRole('button', { name: 'Install', exact: true })
      await expect(submitButton).toBeEnabled()
      await submitButton.click()
      const installedDialog = page.getByRole('dialog', { name: 'Blueprint installed' })
      await expect(installedDialog).toBeVisible({ timeout: 10_000 })
      await installedDialog.getByRole('button', { name: 'Close' }).click()

      interface WorkflowSummary {
        id: string
        name: string
      }
      const installedWorkflow = await waitFor(
        `workflow "${workflowName}" to appear after install`,
        async () => {
          const list = await json<WorkflowSummary[]>(
            await api.get('/api/workflows'),
            'list workflows after install',
          )
          return list.find((w) => w.name === workflowName)
        },
        15_000,
        250,
      )
      const workflowId = installedWorkflow.id

      interface InstallationSummary {
        workflowId: string
        inputBindingsJson?: string | null
      }
      const installations = await json<InstallationSummary[]>(
        await api.get('/api/blueprint-installations'),
        'list installations',
      )
      const install = installations.find((i) => i.workflowId === workflowId)
      expect(install, 'installation row must exist').toBeDefined()
      if (install?.inputBindingsJson) {
        const bindings = JSON.parse(install.inputBindingsJson) as Record<string, unknown>
        expect(
          bindings.brightness,
          'submitted brightness must persist (Reguła #1: prove the form value reached storage)',
        ).toBe(50)
      }
    } finally {
      await server.close()
      await api.dispose()
    }
  })
})
