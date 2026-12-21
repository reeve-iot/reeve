import type { APIRequestContext } from '@playwright/test'
import { json } from './api'
import { REPLICAS_POOL_ID } from './pools'

export interface SiloPlacement {
  address: string
  ip: string
}

export interface PoolPlacement {
  instances: SiloPlacement[]
  scopes: SiloPlacement[]
}

export async function readPlacement(api: APIRequestContext, instanceId: string, pluginTypeId: string): Promise<PoolPlacement> {
  const query = new URLSearchParams({ instanceId, pluginTypeId })
  return json<PoolPlacement>(
    await api.get(`/api/test/pools/${REPLICAS_POOL_ID}/placement?${query}`),
    `read where the pool ${REPLICAS_POOL_ID} holds ${pluginTypeId}`,
  )
}
