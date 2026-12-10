import { z } from 'zod'
import { guidSchema } from './generated/primitives'
import { analyticsSeriesConfigSchema } from './generated/dashboards'

export const dashboardElementIdSchema = z.string().min(1)

export const widgetTypeSchema = z.enum([
  'device',
  'text',
  'clock',
  'statCard',
  'image',
  'link',
  'historicalChart',
  'statisticsTable',
  'map',
  'camera',
  'utility',
  'scene',
  'weather',
  'room',
  'custom',
])

export const statMetricSchema = z.enum(['min', 'max', 'avg', 'median', 'stddev', 'count', 'sum', 'first', 'last', 'range', 'p95'])

export const widgetBaseSchema = z.object({
  id: dashboardElementIdSchema,
  type: widgetTypeSchema,
  label: z.string().nullable(),
})

export const deviceWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('device'),
  deviceId: guidSchema,
  hiddenCapabilities: z.array(z.string()),
})

export const textWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('text'),
  content: z.string(),
  fontSize: z.enum(['small', 'medium', 'large']),
  fontStyle: z.enum(['normal', 'bold', 'italic']),
})

export const clockWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('clock'),
  format: z.enum(['digital', 'analog']),
  timezone: z.string().nullable(),
})

export const statCardWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('statCard'),
  title: z.string(),
  value: z.string(),
  subtitle: z.string(),
})

export const imageWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('image'),
  url: z.string(),
})

export const linkWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('link'),
  href: z.string(),
  external: z.boolean(),
})

export const historicalChartWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('historicalChart'),
  timeRangeHours: z.union([z.literal(1), z.literal(6), z.literal(24), z.literal(168), z.literal(720)]),
  series: z.array(analyticsSeriesConfigSchema.extend({ id: dashboardElementIdSchema, color: z.string().nullable() })),
})

export const statisticsTableWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('statisticsTable'),
  timeRangeHours: z.union([z.literal(1), z.literal(6), z.literal(24), z.literal(168), z.literal(720)]),
  series: z.array(analyticsSeriesConfigSchema.extend({ id: dashboardElementIdSchema, color: z.string().nullable() })),
  metrics: z.array(statMetricSchema),
})

export const mapWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('map'),
  centerLat: z.number(),
  centerLng: z.number(),
  zoom: z.number(),
  showLocations: z.boolean(),
  showGeofences: z.boolean(),
  historyHours: z.number(),
  tileUrl: z.string().nullable().optional().transform(v => v ?? null),
  tileAttribution: z.string().nullable().optional().transform(v => v ?? null),
})

export const cameraEntrySchema = z.object({
  id: dashboardElementIdSchema,
  label: z.string(),
  source: z.enum(['url', 'device']).optional(),
  url: z.string(),
  streamType: z.enum(['snapshot', 'mjpeg', 'hls']),
  refreshIntervalSeconds: z.number(),
  deviceId: z.string().optional(),
})

export const cameraWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('camera'),
  cameras: z.array(cameraEntrySchema).optional(),
  gridColumns: z.number().optional(),
})

export const utilityWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('utility'),
  utilityTypes: z.array(z.string()),
  meterIds: z.array(z.string()).nullable(),
  tariffPlanId: z.string().nullable(),
  granularity: z.string(),
  groupBy: z.string(),
  displayMode: z.enum(['usage', 'cost', 'both']),
  includeFixedCosts: z.boolean(),
  periodMode: z.enum(['month', 'billingCycle']),
  billingCycleDay: z.number(),
  currency: z.string().optional(),
  showProjection: z.boolean(),
  showComparison: z.boolean(),
  multiMeter: z.boolean(),
  budgetLimit: z.number().nullable(),
})

export const sceneWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('scene'),
  sceneId: z.string(),
})

export const weatherWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('weather'),
  latitude: z.number(),
  longitude: z.number(),
  units: z.enum(['metric', 'imperial']),
})

export const roomSummaryWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('room'),
  roomId: z.string(),
})

export const customWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('custom'),
  config: z.record(z.string(), z.unknown()),
  dataBindings: z.record(z.string(), z.unknown()),
  installationId: z.string().nullish(),
  repositoryId: z.string().nullish(),
  catalogWidgetId: z.string().nullish(),
})

export const helperBooleanWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('helperBoolean'),
  helperId: z.string(),
})

export const helperNumberWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('helperNumber'),
  helperId: z.string(),
})

export const helperCounterWidgetSchema = widgetBaseSchema.extend({
  type: z.literal('helperCounter'),
  helperId: z.string(),
})

export const widgetSchema = z.discriminatedUnion('type', [
  deviceWidgetSchema,
  textWidgetSchema,
  clockWidgetSchema,
  statCardWidgetSchema,
  imageWidgetSchema,
  linkWidgetSchema,
  historicalChartWidgetSchema,
  statisticsTableWidgetSchema,
  mapWidgetSchema,
  cameraWidgetSchema,
  utilityWidgetSchema,
  sceneWidgetSchema,
  weatherWidgetSchema,
  roomSummaryWidgetSchema,
  helperBooleanWidgetSchema,
  helperNumberWidgetSchema,
  helperCounterWidgetSchema,
  customWidgetSchema,
])

export type Container = {
  id: string
  layout: 'leaf' | 'rows' | 'columns'
  sizes: number[]
  children: Container[]
  widgets: z.infer<typeof widgetSchema>[]
  flow?: 'grid'
}

const tolerantWidgetsSchema = z.array(z.unknown()).transform((items) =>
  items.flatMap((item): z.infer<typeof widgetSchema>[] => {
    const result = widgetSchema.safeParse(item)
    if (result.success) return [result.data]
    console.warn('[dashboard] Dropping malformed widget (schema validation failed):', z.flattenError(result.error))
    return []
  })
)

export const containerSchema: z.ZodType<Container> = z.lazy(() => z.object({
  id: dashboardElementIdSchema,
  layout: z.enum(['leaf', 'rows', 'columns']),
  sizes: z.array(z.number()),
  children: z.array(containerSchema),
  widgets: tolerantWidgetsSchema,
  flow: z.literal('grid').optional(),
}))

export const dashboardDefinitionSchema = z.object({
  version: z.literal(1),
  rootContainer: containerSchema,
})

export type DashboardDefinition = z.infer<typeof dashboardDefinitionSchema>
export type Widget = z.infer<typeof widgetSchema>
