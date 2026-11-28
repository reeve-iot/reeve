import { describe, expect, it } from 'vitest'
import { PERMISSION_LABELS, permissionLabel, permissionRisk } from './pluginPermissionLabels'

describe('pluginPermissionLabels — workloads.deploy', () => {
  it('has a human label distinct from the raw code', () => {
    expect(PERMISSION_LABELS['workloads.deploy']).toBeDefined()
    expect(permissionLabel('workloads.deploy')).not.toBe('workloads.deploy')
    expect(permissionLabel('workloads.deploy')).toMatch(/deploy|workload|sidecar/i)
  })

  it('is classified high risk', () => {
    expect(permissionRisk('workloads.deploy')).toBe('high')
  })
})
