import { describe, expect, it } from 'vitest'
import { adoptableWorkloads } from './resourceAdoption'

const workload = (over: Record<string, unknown> = {}) => ({
  workloadId: 'z2m',
  isAdded: false,
  resourcesChanged: true,
  fromResources: { requestsCpu: null, requestsMemory: null, limitsCpu: '100m', limitsMemory: null },
  toResources: { requestsCpu: null, requestsMemory: null, limitsCpu: '250m', limitsMemory: null },
  operatorResourceOverrides: { requestsCpu: null, requestsMemory: null, limitsCpu: '50m', limitsMemory: null },
  ...over,
})

describe('adoptableWorkloads', () => {
  it('lists a workload whose declaration moved and which has an override', () => {
    expect(adoptableWorkloads([workload()] as never)).toHaveLength(1)
  })

  it('skips a workload with no override — the new declaration applies by itself', () => {
    expect(adoptableWorkloads([workload({ operatorResourceOverrides: null })] as never)).toHaveLength(0)
  })

  it('skips a workload whose declaration did not move', () => {
    expect(adoptableWorkloads([workload({ resourcesChanged: false })] as never)).toHaveLength(0)
  })

  it('skips an added workload — there is no previous declaration to move from', () => {
    expect(adoptableWorkloads([workload({ isAdded: true })] as never)).toHaveLength(0)
  })

  it('reports only the axes that actually moved', () => {
    const [entry] = adoptableWorkloads([workload()] as never)
    expect(entry.axes.map((a) => a.axis)).toEqual(['limitsCpu'])
    expect(entry.axes[0]).toMatchObject({ from: '100m', to: '250m', override: '50m' })
  })

  it('does not offer an axis that moved but carries no override', () => {
    const [entry] = adoptableWorkloads([
      workload({
        fromResources: { requestsCpu: null, requestsMemory: null, limitsCpu: '100m', limitsMemory: '256Mi' },
        toResources: { requestsCpu: null, requestsMemory: null, limitsCpu: '250m', limitsMemory: '512Mi' },
        operatorResourceOverrides: { requestsCpu: null, requestsMemory: null, limitsCpu: '50m', limitsMemory: null },
      }),
    ] as never)

    expect(entry.axes.map((a) => a.axis)).toEqual(['limitsCpu'])
  })

  it('treats a same-value-different-unit pair as unmoved', () => {
    const entries = adoptableWorkloads([
      workload({
        fromResources: { requestsCpu: null, requestsMemory: null, limitsCpu: null, limitsMemory: '1Gi' },
        toResources: { requestsCpu: null, requestsMemory: null, limitsCpu: null, limitsMemory: '1024Mi' },
        operatorResourceOverrides: { requestsCpu: null, requestsMemory: null, limitsCpu: null, limitsMemory: '512Mi' },
      }),
    ] as never)

    expect(entries).toHaveLength(0)
  })

  it('flags an override that sits below the new declaration', () => {
    const [entry] = adoptableWorkloads([workload()] as never)
    expect(entry.axes[0].overrideBelowNewDeclaration).toBe(true)
  })

  it('does not flag an override that sits above the new declaration', () => {
    const [entry] = adoptableWorkloads([
      workload({
        operatorResourceOverrides: {
          requestsCpu: null, requestsMemory: null, limitsCpu: '900m', limitsMemory: null,
        },
      }),
    ] as never)

    expect(entry.axes[0].overrideBelowNewDeclaration).toBe(false)
  })

  it('compares a bare core count against millicores rather than reading them as the same number', () => {
    const [entry] = adoptableWorkloads([
      workload({
        operatorResourceOverrides: {
          requestsCpu: null, requestsMemory: null, limitsCpu: '1', limitsMemory: null,
        },
      }),
    ] as never)

    expect(entry.axes[0].overrideBelowNewDeclaration).toBe(false)
  })

  it('offers the axis when the declaration moved in the kubernetes decimal kilo suffix', () => {
    const [entry] = adoptableWorkloads([
      workload({
        fromResources: { requestsCpu: null, requestsMemory: null, limitsCpu: null, limitsMemory: '500000k' },
        toResources: { requestsCpu: null, requestsMemory: null, limitsCpu: null, limitsMemory: '1000000k' },
        operatorResourceOverrides: {
          requestsCpu: null, requestsMemory: null, limitsCpu: null, limitsMemory: '600000k',
        },
      }),
    ] as never)

    expect(entry.axes.map((a) => a.axis)).toEqual(['limitsMemory'])
    expect(entry.axes[0].overrideBelowNewDeclaration).toBe(true)
  })
})
