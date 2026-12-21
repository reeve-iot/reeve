import type { APIRequestContext } from '@playwright/test'
import { json } from './api'
import { REPLICAS_POOL_ID } from './pools'

export interface SiloPlacement {
  address: string
  ip: string
}

export interface PoolPlacement {
  instance: SiloPlacement | null
  scopes: SiloPlacement[]
}

export async function readPlacement(api: APIRequestContext, instanceId: string, pluginTypeId: string): Promise<PoolPlacement> {
  const query = new URLSearchParams({ instanceId, pluginTypeId })
  const body = await json<{ instance?: SiloPlacement | null; scopes: SiloPlacement[] }>(
    await api.get(`/api/test/pools/${REPLICAS_POOL_ID}/placement?${query}`),
    `read where the pool ${REPLICAS_POOL_ID} holds ${pluginTypeId}`,
  )
  return { instance: body.instance ?? null, scopes: body.scopes }
}
