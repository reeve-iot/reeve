import { z } from 'zod'

export const basicTilePresentationSchema = z.enum(['auto', 'light', 'outlet'])
export type BasicTilePresentation = z.infer<typeof basicTilePresentationSchema>

export const basicTileStateLineSchema = z.union([z.literal('auto'), z.array(z.string()).min(1).max(2)])
export type BasicTileStateLine = z.infer<typeof basicTileStateLineSchema>
