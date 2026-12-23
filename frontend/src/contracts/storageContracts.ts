import { z } from 'zod'
import {
  objectStorageMigrationStateSchema as objectStorageMigrationStateWireSchema,
  objectStorageProviderKindSchema,
  saveObjectStorageProviderRequestSchema as saveObjectStorageProviderRequestWireSchema,
} from './generated/identity'

export const objectStorageProviderNamePattern = /^[a-z0-9][a-z0-9-]{0,62}$/

export const saveObjectStorageProviderRequestSchema = saveObjectStorageProviderRequestWireSchema.extend({
  name: z.string().regex(objectStorageProviderNamePattern).optional(),
  kind: objectStorageProviderKindSchema.exclude(['database']).optional(),
  forcePathStyle: z.boolean(),
})

export type SaveObjectStorageProviderRequest = z.infer<typeof saveObjectStorageProviderRequestSchema>

export const objectStorageMigrationStateSchema = objectStorageMigrationStateWireSchema.extend({
  status: z.enum(['pending', 'copying', 'done', 'failed']).nullable().catch('failed'),
})

export type ObjectStorageMigrationState = z.infer<typeof objectStorageMigrationStateSchema>
