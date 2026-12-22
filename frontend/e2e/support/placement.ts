import type { APIRequestContext } from '@playwright/test'
import { FatalWaitError } from './api'
import { REPLICAS_POOL_ID } from './pools'

const UNSETTLED_ANSWERS = [
  { status: 404, text: 'holds no connection to the pool' },
  { status: 503, text: 'membership is changing' },
]

export interface SiloPlacement {
  address: string
  ip: string
}

export interface PoolPlacement {
  settled: true
  instances: SiloPlacement[]
  scopes: SiloPlacement[]
}

export type PlacementAnswer = PoolPlacement | { settled: false; message: string }

export async function readPlacement(api: APIRequestContext, instanceId: string, pluginTypeId: string): Promise<PlacementAnswer> {
  const query = new URLSearchParams({ instanceId, pluginTypeId })
  const response = await api.get(`/api/test/pools/${REPLICAS_POOL_ID}/placement?${query}`)
  const body = await response.text()
  if (response.ok()) {
    return { ...(JSON.parse(body) as Omit<PoolPlacement, 'settled'>), settled: true }
  }
  const message = `read where the pool ${REPLICAS_POOL_ID} holds ${pluginTypeId} answered ${response.status()}: ${body}`
  if (UNSETTLED_ANSWERS.some((answer) => answer.status === response.status() && body.includes(answer.text))) {
    return { settled: false, message }
  }
  throw new FatalWaitError(message)
}

export async function requirePlacement(api: APIRequestContext, instanceId: string, pluginTypeId: string): Promise<PoolPlacement> {
  const answer = await readPlacement(api, instanceId, pluginTypeId)
  if (!answer.settled) {
    throw new Error(answer.message)
  }
  return answer
}

export function describeSilos(silos: SiloPlacement[]) {
  return silos.map((silo) => silo.address).join(', ') || 'no silo'
}
