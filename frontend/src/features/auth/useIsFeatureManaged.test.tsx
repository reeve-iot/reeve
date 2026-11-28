import { renderHook } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { featureKeys } from '../../contracts/featureKeys'
import { buildUser } from '../../test/fixtures'
import { useAuthStore, useIsCapabilityOn, useIsFeatureManaged } from './authStore'

describe('useIsFeatureManaged', () => {
  it('is true only for a feature listed in the flags of the signed-in user', () => {
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['egress.view'], ['Administrator'], { matterBridge: false, managedFeatures: [featureKeys.egress] }),
    })

    expect(renderHook(() => useIsFeatureManaged(featureKeys.egress)).result.current).toBe(true)
    expect(renderHook(() => useIsFeatureManaged(featureKeys.oidc)).result.current).toBe(false)
  })

  it('is false without a user and when the flags carry no managed list', () => {
    expect(renderHook(() => useIsFeatureManaged(featureKeys.egress)).result.current).toBe(false)

    useAuthStore.setState({ status: 'authenticated', user: { ...buildUser(['egress.view']), features: undefined } })
    expect(renderHook(() => useIsFeatureManaged(featureKeys.egress)).result.current).toBe(false)
  })

  it('follows a change of the user in the store', () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser(['egress.view']) })
    const { result, rerender } = renderHook(() => useIsFeatureManaged(featureKeys.egress))
    expect(result.current).toBe(false)

    useAuthStore.getState().updateCurrentUser(
      buildUser(['egress.view'], ['Administrator'], { matterBridge: true, managedFeatures: [featureKeys.egress] }),
    )
    rerender()

    expect(result.current).toBe(true)
  })
})

describe('useIsCapabilityOn', () => {
  it('is off only when the flags of the signed-in user say the deployment switched it off', () => {
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['workflows.view'], ['Administrator'], { matterBridge: true, managedFeatures: [], cSharpScripting: false }),
    })
    expect(renderHook(() => useIsCapabilityOn('cSharpScripting')).result.current).toBe(false)

    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['workflows.view'], ['Administrator'], { matterBridge: true, managedFeatures: [], cSharpScripting: true }),
    })
    expect(renderHook(() => useIsCapabilityOn('cSharpScripting')).result.current).toBe(true)
  })

  it('is on when the flags do not name the switch, as from an older backend, and without a user', () => {
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['workflows.view'], ['Administrator'], { matterBridge: true, managedFeatures: [] }),
    })
    expect(renderHook(() => useIsCapabilityOn('cSharpScripting')).result.current).toBe(true)

    useAuthStore.setState({ status: 'anonymous', user: null })
    expect(renderHook(() => useIsCapabilityOn('cSharpScripting')).result.current).toBe(true)
  })
})
