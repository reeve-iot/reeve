import { expect, type APIRequestContext } from '@playwright/test'
import { FatalWaitError, installRelease, json, waitFor } from './api'
import { KUBE_MIRROR_REGISTRY } from './env'
import { readPlacement, type PoolPlacement } from './placement'
import { ensureReplicatedPool, REPLICAS_POOL_ID } from './pools'

export const PROBE_TYPE_ID = 'roll.probe'

const HELD_DEADLINE_MS = 20_000

export interface ProbeSubmit {
  done?: boolean
  actionResult?: { instanceId?: string; machine?: string } | null
}

async function probeInstanceIds(api: APIRequestContext) {
  const instances = await json<Array<{ id: string; pluginTypeId: string }>>(
    await api.get('/api/plugins/instances'),
    'get plugin instances',
  )
  return instances.filter((instance) => instance.pluginTypeId === PROBE_TYPE_ID).map((instance) => instance.id)
}

export async function ensureProbeInstalled(api: APIRequestContext) {
  const types = await json<Array<{ pluginTypeId: string }>>(await api.get('/api/plugins/types'), 'get plugin types')
  if (!types.some((type) => type.pluginTypeId === PROBE_TYPE_ID)) {
    const slug = `${KUBE_MIRROR_REGISTRY}/roll/probe`
    const repositories = await json<Array<{ id: string; slug: string }>>(
      await api.get('/api/plugins/repositories'),
      'list plugin repositories',
    )
    const repository = repositories.find((candidate) => candidate.slug === slug) ?? await json<{ id: string }>(
      await api.post('/api/plugins/repositories', {
        data: { slug, displayName: 'Probe (local mirror)', provider: 'Oci' },
      }),
      'add the probe OCI repository',
    )
    await expect(await api.post(`/api/plugins/repositories/${repository.id}/sync`), 'sync the probe repository').toBeOK()
    const releases = await json<Array<{ version: string }>>(
      await api.get(`/api/plugins/repositories/${repository.id}/releases`),
      'list probe releases',
    )
    expect(releases.length, 'probe releases in the mirror').toBeGreaterThan(0)
    await installRelease(
      api,
      repository.id,
      { version: releases[0].version, displayName: 'E2E Probe', isEnabled: true, poolId: REPLICAS_POOL_ID },
      'the probe plugin',
    )
  }
  await ensureReplicatedPool(api)
}

export async function removeProbeInstances(api: APIRequestContext) {
  for (const id of await probeInstanceIds(api)) {
    await expect(await api.delete(`/api/plugins/instances/${id}`), `delete the probe instance ${id}`).toBeOK()
  }
}

async function startAction(api: APIRequestContext, instanceId: string, actionId: 'probe' | 'release') {
  return waitFor(`the action ${actionId} to start on the probe instance ${instanceId}`, async () => {
    const response = await api.post(`/api/plugins/${instanceId}/actions/${actionId}/start`)
    if (!response.ok()) {
      throw new Error(`start answered ${response.status()}: ${await response.text()}`)
    }
    return (await response.json()) as { flowId: string; step: { id: string } }
  }, 60_000, 1_000)
}

async function submitAction(api: APIRequestContext, flow: { flowId: string; step: { id: string } }) {
  return json<ProbeSubmit>(
    await api.post(`/api/plugins/config-flow/${flow.flowId}/submit`, { data: { stepId: flow.step.id, answers: {} } }),
    `submit the action step ${flow.step.id}`,
  )
}

export async function createProbeInstance(api: APIRequestContext) {
  const { id } = await json<{ id: string }>(
    await api.post('/api/plugins/instances', {
      data: { pluginTypeId: PROBE_TYPE_ID, displayName: `E2E Probe ${Date.now()}`, isEnabled: true, config: {} },
    }),
    'create a probe instance',
  )
  return id
}

export async function runHeldProbe(api: APIRequestContext, instanceId: string) {
  const probe = await startAction(api, instanceId, 'probe')
  await waitFor(`no type scope of ${PROBE_TYPE_ID} to be left before the probe step`, async () => {
    const placement = await readPlacement(api, instanceId, PROBE_TYPE_ID)
    if (placement.connected && placement.scopes.length === 0) {
      return true
    }
    throw new Error(`scopes still active or unknown: ${JSON.stringify(placement)}`)
  }, HELD_DEADLINE_MS)

  let ended: string | undefined
  const submitted = submitAction(api, probe)
  submitted.then(
    (result) => { ended = `it answered ${JSON.stringify(result)}` },
    (error: unknown) => { ended = String(error) },
  )

  const release = async () => submitAction(api, await startAction(api, instanceId, 'release'))
  let held: PoolPlacement
  try {
    held = await waitFor('the held step to show one type scope beside the instance', async () => {
      if (ended) {
        throw new FatalWaitError(`the probe step ended before it was released: ${ended}`)
      }
      const placement = await readPlacement(api, instanceId, PROBE_TYPE_ID)
      if (placement.connected && placement.instances.length === 1 && placement.scopes.length === 1) {
        return placement
      }
      throw new Error(`placement: ${JSON.stringify(placement)}`)
    }, HELD_DEADLINE_MS)
  } catch (error) {
    if (!ended) {
      await release()
    }
    throw error
  }
  await release()

  return { instance: held.instances[0], scope: held.scopes[0], result: await submitted }
}
