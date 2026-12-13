import { describe, expect, it } from 'vitest'
import type { PluginMarketplaceDetail, PluginMarketplaceInstance } from '../../contracts/generated/plugins'
import { installTargetOf } from './pluginInstallShared'

const instance: PluginMarketplaceInstance = {
  pluginInstanceId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
  displayName: 'Living room',
  isEnabled: true,
  currentVersion: '1.0.0',
}

const otherInstance: PluginMarketplaceInstance = {
  pluginInstanceId: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
  displayName: 'Kitchen',
  isEnabled: false,
  currentVersion: '1.0.0',
}

function detailFixture(overrides: Partial<PluginMarketplaceDetail> = {}): PluginMarketplaceDetail {
  return {
    repositoryId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
    slug: 'acme/plugin',
    displayName: 'Plugin',
    author: null,
    description: null,
    readmeUrl: null,
    latestVersion: '2.0.0',
    signatureStatus: 'Signed',
    capabilities: [],
    screenshotUrls: [],
    iconUrl: null,
    installCount: 0,
    lastUpdatedUtc: '2026-05-20T10:00:00Z',
    manifestJson: '{}',
    releases: [],
    installedInstances: [],
    autoUpdateMode: 'None',
    isInstalled: false,
    ...overrides,
  }
}

describe('installTargetOf', () => {
  it('namesAFreshInstallForATypeThatIsNotInstalled', () => {
    expect(installTargetOf(detailFixture())).toEqual({ kind: 'install' })
  })

  it('namesTheFirstInstanceOfAnInstalledType', () => {
    const target = installTargetOf(detailFixture({ isInstalled: true, installedInstances: [instance, otherInstance] }))

    expect(target).toEqual({ kind: 'changeVersion', instance })
  })

  it('namesAVersionChangeWithoutAnInstanceForAnInstalledTypeWithNone', () => {
    const target = installTargetOf(detailFixture({ isInstalled: true, installedInstances: [] }))

    expect(target).toEqual({ kind: 'changeVersion', instance: null })
  })

  it('namesTheFirstInstanceOfTheOtherSourceOnASourceSwitch', () => {
    const installedFrom = { repositoryId: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb', slug: 'acme/original', installedVersion: '1.0.0' }

    expect(installTargetOf(detailFixture({ installedFrom: { ...installedFrom, instances: [instance] } })))
      .toEqual({ kind: 'changeVersion', instance })
    expect(installTargetOf(detailFixture({ installedFrom: { ...installedFrom, instances: [] } })))
      .toEqual({ kind: 'changeVersion', instance: null })
  })
})
