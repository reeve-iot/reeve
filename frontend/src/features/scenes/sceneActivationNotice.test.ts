import { describe, expect, it } from 'vitest'
import { describeSceneActivation } from './sceneActivationNotice'

const skip = (deviceId: string, reason: string) => ({ deviceId, reason })

describe('describeSceneActivation', () => {
  it('calls a scene activated only when every action reached its device', () => {
    expect(describeSceneActivation({ dispatchedActionCount: 3, skippedActions: [] }, 'operator'))
      .toEqual({ message: 'Scene activated successfully', severity: 'success' })
    expect(describeSceneActivation({ dispatchedActionCount: 3, skippedActions: [] }, 'resident'))
      .toEqual({ message: 'Scene activated', severity: 'success' })
  })

  it('reports a partly applied scene as a warning naming each reason', () => {
    const result = {
      dispatchedActionCount: 2,
      skippedActions: [skip('a', 'DeviceOffline'), skip('a', 'DeviceOffline'), skip('b', 'CommandFailed')],
    }

    expect(describeSceneActivation(result, 'operator')).toEqual({
      message: 'Scene partly activated — 3 of 5 actions skipped (2 offline, 1 not carried out)',
      severity: 'warning',
    })
    expect(describeSceneActivation(result, 'resident')).toEqual({
      message: 'Scene partly activated — 1 device offline, 1 device did not carry out the command',
      severity: 'warning',
    })
  })

  it('reports a scene none of whose actions was delivered as an error', () => {
    expect(describeSceneActivation({ dispatchedActionCount: 0, skippedActions: [skip('a', 'CommandFailed')] }, 'operator'))
      .toEqual({ message: 'Scene not activated — its action skipped (1 not carried out)', severity: 'error' })
    expect(describeSceneActivation({ dispatchedActionCount: 0, skippedActions: [skip('a', 'DeviceTimeout'), skip('b', 'Brand-new')] }, 'operator'))
      .toEqual({ message: 'Scene not activated — all 2 actions skipped (1 no answer, 1 Brand-new)', severity: 'error' })
  })

  it('counts each device once per reason for a resident and calls an unknown reason skipped', () => {
    const result = {
      dispatchedActionCount: 0,
      skippedActions: [skip('a', 'DeviceOffline'), skip('a', 'DeviceOffline'), skip('b', 'DeviceOffline'), skip('c', 'Brand-new')],
    }

    expect(describeSceneActivation(result, 'resident'))
      .toEqual({ message: 'Scene not activated — 2 devices offline, 1 device skipped', severity: 'error' })
  })
})
