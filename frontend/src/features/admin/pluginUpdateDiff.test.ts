import { describe, expect, it } from 'vitest'
import { isCleanUpdateDiff, updateWizardSteps } from './pluginUpdateDiff'
import type { WorkloadUpdateDiffResponse } from '../../contracts/generated/workloads'

const cleanPreview: WorkloadUpdateDiffResponse = {
  ok: true,
  error: null,
  pluginInstanceId: '77777777-7777-7777-7777-777777777777',
  fromVersion: '1.0.0',
  toVersion: '1.1.0',
  workloads: [{
    workloadId: 'coordinator',
    isAdded: false,
    fromDigest: 'sha256:a',
    toDigest: 'sha256:b',
    digestChanged: true,
    securityChange: 'Unchanged',
    escalations: [],
    narrowings: [],
    informationalChanges: [],
    protocolFloorRaised: false,
    protocolUnparseable: false,
    newRequiredParameters: [],
    addedWorkloadRequiresApproval: false,
  }],
  addedWorkloadIds: [],
  removedWorkloadIds: [],
  anySecurityEscalation: false,
  anyProtocolFloorRaised: false,
  anyProtocolUnparseable: false,
  anyNewRequiredParameters: false,
  anyAddedWorkloadRequiresApproval: false,
  requiresApprove: false,
  informationalNotes: [],
  instances: [],
}

const noAsks = { permissions: [], deviceTypes: [], hosts: [] }

describe('isCleanUpdateDiff', () => {
  it('is clean when nothing changed', () => {
    expect(isCleanUpdateDiff(cleanPreview, noAsks)).toBe(true)
  })

  it('is NOT clean when the preview could not be built (fail-closed)', () => {
    expect(isCleanUpdateDiff({ ...cleanPreview, ok: false, error: 'boom' }, noAsks)).toBe(false)
  })

  it('is NOT clean when the preview is still loading', () => {
    expect(isCleanUpdateDiff(null, noAsks)).toBe(false)
  })

  it('is NOT clean when approve is required', () => {
    expect(isCleanUpdateDiff({ ...cleanPreview, requiresApprove: true }, noAsks)).toBe(false)
  })

  it('is NOT clean when a workload escalates privileges', () => {
    const preview = {
      ...cleanPreview,
      workloads: [{ ...cleanPreview.workloads[0], securityChange: 'Escalation', escalations: ['hostNetwork'] }],
    }
    expect(isCleanUpdateDiff(preview, noAsks)).toBe(false)
  })

  it('is NOT clean when only a non-preferred instance of the type escalates', () => {
    const escalating = { ...cleanPreview.workloads[0], securityChange: 'Escalation', escalations: ['hostNetwork'] }
    const preview = {
      ...cleanPreview,
      instances: [
        { moduleInstanceId: cleanPreview.pluginInstanceId, ok: true, error: null, requiresApprove: false, workloads: cleanPreview.workloads },
        { moduleInstanceId: '88888888-8888-8888-8888-888888888888', ok: true, error: null, requiresApprove: false, workloads: [escalating] },
      ],
    }
    expect(isCleanUpdateDiff(preview, noAsks)).toBe(false)
  })

  it('is NOT clean when a workload is added', () => {
    expect(isCleanUpdateDiff({ ...cleanPreview, addedWorkloadIds: ['gateway'] }, noAsks)).toBe(false)
  })

  it('is NOT clean when new required parameters appear', () => {
    expect(isCleanUpdateDiff({ ...cleanPreview, anyNewRequiredParameters: true }, noAsks)).toBe(false)
  })

  it('is NOT clean when a new permission is asked for', () => {
    const asks = { ...noAsks, permissions: [{ code: 'devices.write', description: 'Write devices' }] }
    expect(isCleanUpdateDiff(cleanPreview, asks)).toBe(false)
  })

  it('is NOT clean when a new device type is asked for', () => {
    expect(isCleanUpdateDiff(cleanPreview, { ...noAsks, deviceTypes: ['lock'] })).toBe(false)
  })

  it('is NOT clean when a new host is asked for', () => {
    expect(isCleanUpdateDiff(cleanPreview, { ...noAsks, hosts: ['api.acme.com'] })).toBe(false)
  })

  it('stays clean when only narrowings and informational changes are present', () => {
    const preview = {
      ...cleanPreview,
      workloads: [{
        ...cleanPreview.workloads[0],
        securityChange: 'Narrowing',
        narrowings: ['privileged'],
        informationalChanges: ['image digest changed'],
      }],
    }
    expect(isCleanUpdateDiff(preview, noAsks)).toBe(true)
  })
})

describe('updateWizardSteps', () => {
  it('returns every step for a fresh install', () => {
    expect(updateWizardSteps({ isUpdate: false, preview: null, hasAsks: false }))
      .toEqual(['consent', 'provider', 'parameters', 'prerequisites', 'deploy'])
  })

  it('collapses a clean update to the deploy step alone', () => {
    expect(updateWizardSteps({ isUpdate: true, preview: cleanPreview, hasAsks: false }))
      .toEqual(['deploy'])
  })

  it('keeps consent when the diff is dirty, and never the provider step', () => {
    expect(updateWizardSteps({ isUpdate: true, preview: { ...cleanPreview, requiresApprove: true }, hasAsks: false }))
      .toEqual(['consent', 'deploy'])
  })

  it('keeps consent when only new permission asks exist', () => {
    expect(updateWizardSteps({ isUpdate: true, preview: cleanPreview, hasAsks: true }))
      .toEqual(['consent', 'deploy'])
  })

  it('adds parameters and prerequisites when new required parameters appear', () => {
    const preview = { ...cleanPreview, anyNewRequiredParameters: true }
    expect(updateWizardSteps({ isUpdate: true, preview, hasAsks: false }))
      .toEqual(['consent', 'parameters', 'prerequisites', 'deploy'])
  })

  it('adds prerequisites when a workload is added', () => {
    const preview = { ...cleanPreview, addedWorkloadIds: ['gateway'] }
    expect(updateWizardSteps({ isUpdate: true, preview, hasAsks: false }))
      .toEqual(['consent', 'prerequisites', 'deploy'])
  })

  it('shows the full consent step while the preview is still loading (fail-closed)', () => {
    expect(updateWizardSteps({ isUpdate: true, preview: null, hasAsks: false }))
      .toEqual(['consent', 'deploy'])
  })

  const withResourcesDelta = (overrides: Record<string, unknown> = {}) => ({
    ...cleanPreview,
    workloads: [{
      ...cleanPreview.workloads[0],
      resourcesChanged: true,
      fromResources: { requestsCpu: null, requestsMemory: null, limitsCpu: '100m', limitsMemory: null },
      toResources: { requestsCpu: null, requestsMemory: null, limitsCpu: '250m', limitsMemory: null },
      operatorResourceOverrides: { requestsCpu: null, requestsMemory: null, limitsCpu: '50m', limitsMemory: null },
      ...overrides,
    }],
  }) as WorkloadUpdateDiffResponse

  it('shows the resources step when a declaration moved and the operator holds an override', () => {
    expect(updateWizardSteps({ isUpdate: true, preview: withResourcesDelta(), hasAsks: false }))
      .toEqual(['resources', 'deploy'])
  })

  it('does not show it when the operator holds no override', () => {
    expect(updateWizardSteps({
      isUpdate: true,
      preview: withResourcesDelta({ operatorResourceOverrides: null }),
      hasAsks: false,
    })).toEqual(['deploy'])
  })

  it('does not show it when the declaration did not move', () => {
    expect(updateWizardSteps({
      isUpdate: true,
      preview: withResourcesDelta({ resourcesChanged: false }),
      hasAsks: false,
    })).toEqual(['deploy'])
  })

  it('never shows it for a fresh install', () => {
    expect(updateWizardSteps({ isUpdate: false, preview: withResourcesDelta(), hasAsks: false }))
      .not.toContain('resources')
  })

  it('sits before deploy and after the dirty-diff steps', () => {
    const preview = { ...withResourcesDelta(), requiresApprove: true }
    expect(updateWizardSteps({ isUpdate: true, preview, hasAsks: false }))
      .toEqual(['consent', 'resources', 'deploy'])
  })
})
