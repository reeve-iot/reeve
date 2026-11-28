import { describe, expect, it } from 'vitest'
import { isPluginUpdateAvailable } from './pluginUpdateAvailable'

describe('isPluginUpdateAvailable', () => {
  it('is true when the latest version is newer', () => {
    expect(isPluginUpdateAvailable('1.0.0', '1.1.0')).toBe(true)
  })

  it('is false when the versions are equal', () => {
    expect(isPluginUpdateAvailable('1.1.0', '1.1.0')).toBe(false)
  })

  it('is false when the installed version is NEWER than the index', () => {
    expect(isPluginUpdateAvailable('2.0.0', '1.9.0')).toBe(false)
  })

  it('compares numerically, not as strings', () => {
    expect(isPluginUpdateAvailable('2.8.0', '2.10.0')).toBe(true)
    expect(isPluginUpdateAvailable('2.10.0', '2.8.0')).toBe(false)
  })

  it('is false when the installed version is unknown', () => {
    expect(isPluginUpdateAvailable(null, '1.1.0')).toBe(false)
    expect(isPluginUpdateAvailable(undefined, '1.1.0')).toBe(false)
  })

  it('offers the release of an installed pre-release but never a pre-release over its release', () => {
    expect(isPluginUpdateAvailable('1.2.4-rc.1', '1.2.4')).toBe(true)
    expect(isPluginUpdateAvailable('1.2.4', '1.2.4-rc.1')).toBe(false)
    expect(isPluginUpdateAvailable('1.2.4-rc.1', '1.2.3')).toBe(false)
  })

  it('offers a later pre-release of the same core over an installed pre-release', () => {
    expect(isPluginUpdateAvailable('1.2.4-rc.1', '1.2.4-rc.2')).toBe(true)
    expect(isPluginUpdateAvailable('1.2.4-rc.2', '1.2.4-rc.10')).toBe(true)
    expect(isPluginUpdateAvailable('1.2.4-rc.2', '1.2.4-rc.1')).toBe(false)
    expect(isPluginUpdateAvailable('1.2.4-rc.1', '1.2.4-rc.1')).toBe(false)
  })

  it('is false when the latest version is missing', () => {
    expect(isPluginUpdateAvailable('1.0.0', '')).toBe(false)
  })
})
