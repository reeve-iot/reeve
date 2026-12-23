import { createServer } from 'node:http'
import type { AddressInfo } from 'node:net'
import { expect, test, type APIRequestContext } from '@playwright/test'
import {
  createWorkflow, getDevices, installRelease, json, newApiContext, resetDatabase, setPropertyNode, waitFor,
} from './support/api'
import { skipWithoutAdminPassword } from './support/prerequisites'

const TYPE_ID = 'e2e-native-lamp'
const REPOSITORY = 'e2e/native-lamp'
const PICTURE = Buffer.from('/9j/4AAQSkZJRgABAQAAAQABAAD/2Q==', 'base64')
const START = '__workflow_input__'
const LIMITS = `uid 1654, no new privileges 1, data limit ${512 * 1024 * 1024}`

interface Lamp {
  id: string
  canonicalState: Record<string, { toggle: boolean }>
}

test.describe('A plugin that is a native program', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run the native plugin test.')

  test('is installed, used, restarted after a crash, updated and uninstalled', async ({ request }) => {
    test.setTimeout(240_000)
    const camera = createServer((_, response) => response.writeHead(200, { 'content-type': 'image/jpeg' }).end(PICTURE))
    await new Promise<void>((resolve) => camera.listen(0, '0.0.0.0', resolve))
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
      await uninstall(api)
      const install = await addSignedRepository(api)
      const release = { version: '1.0.0', displayName: 'Native lamp' }

      await test.step('refuses the install without the required permission', async () => {
        const refused = await api.post(`/api/plugins/repositories/${install}/install`, { data: { ...release, grantedPermissions: [] } })
        expect(refused.status()).toBe(422)
        expect(await refused.json()).toMatchObject({ missingRequiredCodes: ['http.outbound'] })
      })
      const consented = { ...release, grantedPermissions: ['http.outbound'], grantedHosts: ['config:CameraUrl:url'] }
      await installRelease(api, install, consented, 'the native lamp')

      const host = process.env.E2E_WEBHOOK_RECEIVER_HOST ?? 'host.docker.internal'
      const { id: instanceId } = await json<{ id: string }>(
        await api.post('/api/plugins/instances', {
          data: {
            pluginTypeId: TYPE_ID,
            displayName: 'Native lamp',
            isEnabled: true,
            config: { CameraUrl: `http://${host}:${(camera.address() as AddressInfo).port}` },
          },
        }),
        'create the instance',
      )
      await instanceShows(api, instanceId, `Lamp 1.0.0, ${LIMITS}`)
      const lamp = await lampIs(api, false)

      await test.step('takes a command', async () => {
        await switchOn(api, lamp.id)
      })

      await test.step('runs its block in a workflow', async () => {
        await run(api, invertingWorkflow(lamp.id, true))
        await lampIs(api, false)
      })

      await test.step('receives the alert for an issue it raises', async () => {
        await run(api, singleBlock('e2e.native.raise-issue'))
        await lampIs(api, true)
      })

      await test.step('names the address of its camera', async () => {
        const device = (await getDevices(api)).find((candidate) => candidate.deviceType === 'Camera')
        const picture = await api.get(`/api/devices/${device?.id}/camera/snapshot`)
        await expect(picture, 'read the picture').toBeOK()
        expect(await picture.body()).toEqual(PICTURE)
      })

      await test.step('comes back after a crash', async () => {
        await run(api, singleBlock('e2e.native.crash'))
        await lampIs(api, false)
        await expect(() => switchOn(api, lamp.id)).toPass({ timeout: 60_000 })
      })

      await test.step('is updated', async () => {
        await installRelease(api, install, { ...consented, version: '1.1.0', instanceId }, 'the update of the native lamp')
        await instanceShows(api, instanceId, `Lamp 1.1.0, ${LIMITS}`)
        await switchOn(api, lamp.id)
      })

      await test.step('is uninstalled', async () => {
        await uninstall(api)
        expect(await idsOf(api, 'types')).toEqual([])
        expect(await idsOf(api, 'instances')).toEqual([])
      })
    } finally {
      await api.dispose()
      camera.close()
    }
  })
})

async function idsOf(api: APIRequestContext, what: 'instances' | 'types') {
  const all = await json<Array<{ id: string; pluginTypeId: string }>>(await api.get(`/api/plugins/${what}`), `list the plugin ${what}`)
  return all.filter((one) => one.pluginTypeId === TYPE_ID).map((one) => (what === 'types' ? one.pluginTypeId : one.id))
}

async function uninstall(api: APIRequestContext) {
  for (const what of ['instances', 'types'] as const) {
    for (const id of await idsOf(api, what)) {
      await expect(await api.delete(`/api/plugins/${what}/${id}`), `delete ${id}`).toBeOK()
    }
  }
}

async function addSignedRepository(api: APIRequestContext) {
  const mirror = process.env.E2E_MIRROR_REGISTRY ?? '127.0.0.1:5010'
  const manifest = await json<{ annotations: Record<string, string> }>(
    await api.get(`http://${mirror}/v2/${REPOSITORY}/manifests/1.0.0`, { headers: { accept: 'application/vnd.oci.image.manifest.v1+json' } }),
    'read the package in the mirror',
  )
  await expect(
    await api.post('/api/plugins/trusted-keys', { data: { publicKeyMlDsa65: manifest.annotations['e2e.public-key'], signedByIdentifier: 'e2e' } }),
    'trust the key',
  ).toBeOK()
  const slug = `host.docker.internal:${mirror.split(':')[1]}/${REPOSITORY}`
  const known = await json<Array<{ id: string; slug: string }>>(await api.get('/api/plugins/repositories'), 'list the repositories')
  for (const { id } of known.filter((repository) => repository.slug === slug)) {
    await expect(await api.delete(`/api/plugins/repositories/${id}`), 'delete the repository of an earlier run').toBeOK()
  }
  const { id } = await json<{ id: string }>(
    await api.post('/api/plugins/repositories', { data: { slug, displayName: 'Native lamp', provider: 'Oci' } }),
    'add the repository',
  )
  await expect(await api.post(`/api/plugins/repositories/${id}/sync`), 'sync the repository').toBeOK()
  return id
}

async function instanceShows(api: APIRequestContext, instanceId: string, message: string) {
  await expect.poll(async () => {
    const instance = await json<Record<string, unknown>>(await api.get(`/api/plugins/instances/${instanceId}`), 'get the instance')
    return { health: instance.healthStatus, message: instance.healthMessage, signature: instance.signatureStatus }
  }, { timeout: 60_000 }).toEqual({ health: 'Healthy', message, signature: 1 })
}

async function lampIs(api: APIRequestContext, on: boolean) {
  return waitFor(`the lamp to be ${on ? 'on' : 'off'}`, async () => {
    const devices = await json<Array<Lamp & { deviceType: string }>>(await api.get('/api/devices'), 'get devices')
    return devices.find((device) => device.deviceType === 'Light' && device.canonicalState['light.isOn']?.toggle === on)
  }, 60_000)
}

async function switchOn(api: APIRequestContext, deviceId: string) {
  await expect(
    await api.post(`/api/devices/${deviceId}/canonical-commands/by-value`, { data: { values: { 'light.isOn': true } } }),
    'switch the lamp on',
  ).toBeOK()
  await lampIs(api, true)
}

function singleBlock(blockTypeId: string) {
  return { nodes: [{ id: 'block', blockTypeId, position: { x: 160, y: 0 }, configuration: {} }], edges: [] }
}

function invertingWorkflow(deviceId: string, value: boolean) {
  return {
    nodes: [
      { id: START, blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} },
      { id: 'invert', blockTypeId: 'e2e.native.invert', position: { x: 160, y: 0 }, configuration: {} },
      setPropertyNode('switch', { x: 320, y: 0 }, 'Boolean'),
    ],
    edges: [
      { id: 'value', sourceNodeId: START, targetNodeId: 'invert', mappings: { Value: { type: 'literal', literalValue: value } } },
      {
        id: 'result', sourceNodeId: 'invert', targetNodeId: 'switch',
        mappings: {
          Target: { type: 'literal', literalValue: { deviceId, key: 'light.isOn' } },
          Value: { type: 'direct', sourceOutputName: 'Result' },
        },
      },
    ],
  }
}

async function run(api: APIRequestContext, definition: Record<string, unknown>) {
  const { id } = await createWorkflow(api, `Native ${crypto.randomUUID()}`, 'Runs a block of the native lamp', definition)
  return api.post(`/api/workflows/${id}/execute`, { data: {} })
}
