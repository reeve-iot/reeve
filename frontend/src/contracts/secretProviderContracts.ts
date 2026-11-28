import { z } from 'zod'
import { guidSchema } from './primitives'
import { storedSecretInventoryItemSchema as storedSecretInventoryItemWireSchema } from './generated/identity'

export const secretReferenceSchema = z.string().regex(/^ref:[a-z0-9-]+:[^#]+#[^#]+$/).refine((value) => {
  const key = value.slice(value.indexOf('#') + 1)
  const at = key.lastIndexOf('@')
  if (at < 0) return true
  const suffix = key.slice(at + 1)
  const unpinnedKey = /^\d+$/.test(suffix) ? key.slice(0, at) : key
  if (unpinnedKey.endsWith('@')) return false
  if (suffix.length === 0 || /^v\d+$/.test(suffix)) return false
  if (!/^\d+$/.test(suffix)) return true
  const version = Number(suffix)
  return at > 0 && Number.isInteger(version) && version > 0 && version <= 2147483647
})

export const storedSecretLocationSchema = z.discriminatedUnion('kind', [
  z.object({ kind: z.literal('plugin'), instanceId: guidSchema, fieldName: z.string() }),
  z.object({ kind: z.literal('workload'), workloadId: guidSchema, groupName: z.string(), parameterName: z.string() }),
])

export const storedSecretInventoryItemSchema = storedSecretInventoryItemWireSchema.extend({
  location: storedSecretLocationSchema,
})

export type SecretReference = z.infer<typeof secretReferenceSchema>
export type StoredSecretLocation = z.infer<typeof storedSecretLocationSchema>
export type StoredSecretInventoryItem = z.infer<typeof storedSecretInventoryItemSchema>
