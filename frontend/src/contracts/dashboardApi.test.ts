import { describe, expect, it } from 'vitest'
import { dashboardDefinitionSchema } from './dashboardApi'

const deviceId = '550e8400-e29b-41d4-a716-446655440000'

describe('dashboardDefinitionSchema', () => {
  it('accepts backend dashboard definitions with stable non-UUID layout and widget ids', () => {
    const result = dashboardDefinitionSchema.safeParse({
      version: 1,
      rootContainer: {
        id: 'root',
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: [
          {
            id: 'w1',
            type: 'device',
            label: 'Main Light',
            deviceId,
            hiddenCapabilities: [],
          },
          {
            id: 'w2',
            type: 'map',
            label: 'Home Map',
            centerLat: 52.2297,
            centerLng: 21.0122,
            zoom: 12,
            showLocations: true,
            showGeofences: true,
            historyHours: 24,
          },
        ],
      },
    })

    expect(result.success).toBe(true)
  })

  it('rejects a clock widget missing required "format" field and drops it from output', () => {
    const result = dashboardDefinitionSchema.safeParse({
      version: 1,
      rootContainer: {
        id: 'root',
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: [
          { id: 'bad-clock', type: 'clock', label: null },
          { id: 'good-device', type: 'device', label: 'Light', deviceId, hiddenCapabilities: [] },
        ],
      },
    })

    expect(result.success).toBe(true)
    if (!result.success) return
    const ids = result.data.rootContainer.widgets.map((w) => w.id)
    expect(ids).not.toContain('bad-clock')
    expect(ids).toContain('good-device')
  })

  it('rejects a historicalChart widget with a series entry missing required metricName', () => {
    const result = dashboardDefinitionSchema.safeParse({
      version: 1,
      rootContainer: {
        id: 'root',
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: [
          {
            id: 'bad-chart',
            type: 'historicalChart',
            label: 'History',
            timeRangeHours: 24,
            series: [{ id: 's1', deviceId }],
          },
          { id: 'good-device', type: 'device', label: 'Light', deviceId, hiddenCapabilities: [] },
        ],
      },
    })

    expect(result.success).toBe(true)
    if (!result.success) return
    const ids = result.data.rootContainer.widgets.map((w) => w.id)
    expect(ids).not.toContain('bad-chart')
    expect(ids).toContain('good-device')
  })

  it('rejects a statisticsTable widget with an invalid metrics value', () => {
    const result = dashboardDefinitionSchema.safeParse({
      version: 1,
      rootContainer: {
        id: 'root',
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: [
          {
            id: 'bad-stats',
            type: 'statisticsTable',
            label: 'Stats',
            timeRangeHours: 24,
            series: [{ id: 's1', deviceId, metricName: 'temperature', color: null }],
            metrics: ['not-a-valid-metric'],
          },
          { id: 'good-device', type: 'device', label: 'Light', deviceId, hiddenCapabilities: [] },
        ],
      },
    })

    expect(result.success).toBe(true)
    if (!result.success) return
    const ids = result.data.rootContainer.widgets.map((w) => w.id)
    expect(ids).not.toContain('bad-stats')
    expect(ids).toContain('good-device')
  })

  it('parses dashboard successfully when one widget has an unknown type', () => {
    const result = dashboardDefinitionSchema.safeParse({
      version: 1,
      rootContainer: {
        id: 'root',
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: [
          { id: 'w1', type: 'device', label: 'Light', deviceId, hiddenCapabilities: [] },
          { id: 'w2', type: 'totally_unknown_type_xyz', label: 'Bad' },
        ],
      },
    })

    expect(result.success).toBe(true)
    if (!result.success) return
    expect(result.data.rootContainer.widgets).toHaveLength(1)
    expect(result.data.rootContainer.widgets[0].type).toBe('device')
  })

  it('keeps all valid widgets when one widget is missing required fields', () => {
    const result = dashboardDefinitionSchema.safeParse({
      version: 1,
      rootContainer: {
        id: 'root',
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: [
          { id: 'bad', type: 'clock', label: null },
          { id: 'good', type: 'device', label: 'Light', deviceId, hiddenCapabilities: [] },
        ],
      },
    })

    expect(result.success).toBe(true)
    if (!result.success) return
    expect(result.data.rootContainer.widgets).toHaveLength(1)
    expect(result.data.rootContainer.widgets[0].id).toBe('good')
  })

  it('preserves the gallery-installation reference on a custom widget', () => {
    const result = dashboardDefinitionSchema.safeParse({
      version: 1,
      rootContainer: {
        id: 'root',
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: [
          {
            id: 'w1',
            type: 'custom',
            label: 'Room Light Group',
            config: {},
            dataBindings: {},
            installationId: 'inst-1',
            repositoryId: 'repo-1',
            catalogWidgetId: 'light-group',
          },
        ],
      },
    })

    expect(result.success).toBe(true)
    if (!result.success) return
    expect(result.data.rootContainer.widgets[0]).toMatchObject({
      installationId: 'inst-1',
      repositoryId: 'repo-1',
      catalogWidgetId: 'light-group',
    })
  })

  it('dashboard with all-invalid widgets returns empty widgets array, not failure', () => {
    const result = dashboardDefinitionSchema.safeParse({
      version: 1,
      rootContainer: {
        id: 'root',
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: [
          { id: 'x1', type: 'nonexistent_a', foo: 1 },
          { id: 'x2', type: 'nonexistent_b', bar: 2 },
        ],
      },
    })

    expect(result.success).toBe(true)
    if (!result.success) return
    expect(result.data.rootContainer.widgets).toHaveLength(0)
  })

  it('keeps a camera tile pointed at a device across a parse', () => {
    const result = dashboardDefinitionSchema.safeParse({
      version: 1,
      rootContainer: {
        id: 'root',
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: [
          {
            id: 'w-cam',
            type: 'camera',
            label: 'Cameras',
            cameras: [
              {
                id: 'c1',
                label: 'C922',
                source: 'device',
                deviceId,
                url: '',
                streamType: 'snapshot',
                refreshIntervalSeconds: 30,
              },
            ],
          },
        ],
      },
    })

    expect(result.success).toBe(true)
    if (!result.success) return
    const widget = result.data.rootContainer.widgets[0]
    expect(widget.type).toBe('camera')
    if (widget.type !== 'camera') return
    expect(widget.cameras?.[0]).toMatchObject({ source: 'device', deviceId })
  })

  it('treats a camera entry without a source as a URL camera', () => {
    const result = dashboardDefinitionSchema.safeParse({
      version: 1,
      rootContainer: {
        id: 'root',
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: [
          {
            id: 'w-cam',
            type: 'camera',
            label: 'Cameras',
            cameras: [
              { id: 'c1', label: 'Front door', url: 'https://cam.local/1.jpg', streamType: 'snapshot', refreshIntervalSeconds: 30 },
            ],
          },
        ],
      },
    })

    expect(result.success).toBe(true)
    if (!result.success) return
    const widget = result.data.rootContainer.widgets[0]
    if (widget.type !== 'camera') return
    expect(widget.cameras?.[0].source).toBeUndefined()
  })

  it("keeps a leaf's grid flow, leaves a plain leaf without one, and refuses any other flow", () => {
    const leaf = (flow?: string) => ({ version: 1, rootContainer: { id: 'root', layout: 'leaf', sizes: [], children: [], widgets: [], ...(flow ? { flow } : {}) } })
    const grid = dashboardDefinitionSchema.safeParse(leaf('grid'))
    const plain = dashboardDefinitionSchema.safeParse(leaf())
    expect(grid.success && grid.data.rootContainer.flow).toBe('grid')
    expect(plain.success && plain.data.rootContainer.flow).toBeUndefined()
    expect(dashboardDefinitionSchema.safeParse(leaf('masonry')).success).toBe(false)
  })
})
