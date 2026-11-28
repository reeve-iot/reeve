import { z } from 'zod'
import {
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
