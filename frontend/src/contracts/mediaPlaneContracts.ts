import { z } from 'zod'
import {
  mediaPlaneViewerStatsBucketSchema as mediaPlaneViewerStatsBucketWireSchema,
  mediaPlaneViewerStatsResponseSchema as mediaPlaneViewerStatsResponseWireSchema,
} from './generated/plugins'

export const mediaPlaneViewerStatsWindowSchema = z.enum(['24h', '30d'])

export const mediaPlaneViewerStatsBucketSchema = mediaPlaneViewerStatsBucketWireSchema.extend({
  viewerNetwork: z.enum(['home', 'outside', 'unknown']),
  result: z.enum(['connected', 'fell-back', 'no-fallback', 'unreported']),
  pair: z.enum(['lan', 'public-port', 'stun', 'relay']).nullable(),
})

export const mediaPlaneViewerStatsResponseSchema = mediaPlaneViewerStatsResponseWireSchema.extend({
  window: mediaPlaneViewerStatsWindowSchema,
  buckets: z.array(mediaPlaneViewerStatsBucketSchema),
})

export type MediaPlaneViewerStatsWindow = z.infer<typeof mediaPlaneViewerStatsWindowSchema>
export type MediaPlaneViewerStatsBucket = z.infer<typeof mediaPlaneViewerStatsBucketSchema>
export type MediaPlaneViewerStatsResponse = z.infer<typeof mediaPlaneViewerStatsResponseSchema>
