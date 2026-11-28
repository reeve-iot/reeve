import { describe, expect, it } from 'vitest'
import { pluginSignatureChip, pluginSignatureChipHref } from './pluginSignatureChip'

describe('pluginSignatureChip', () => {
  it('shows the green Signed chip only for a status the backend could actually verify', () => {
    const chip = pluginSignatureChip('Signed')
    expect(chip.label).toBe('Signed')
    expect(chip.color).toBe('success')
  })

  it('never claims Signed for an unverifiable signature, and says whose fix it is', () => {
    const chip = pluginSignatureChip('Unverified')
    expect(chip.label).toBe('Unverified')
    expect(chip.color).toBe('warning')
    expect(chip.title).toContain('no public key is configured')
  })

  it('marks a manifest without a signature as Unsigned', () => {
    const chip = pluginSignatureChip('Unsigned')
    expect(chip.label).toBe('Unsigned')
    expect(chip.color).toBe('default')
  })

  it('renders an unknown status verbatim without claiming anything', () => {
    const chip = pluginSignatureChip('Something-New')
    expect(chip.label).toBe('Something-New')
    expect(chip.color).toBe('default')
  })
})

describe('pluginSignatureChipHref', () => {
  it('sends Unverified to the repository page where the key is configured', () => {
    expect(pluginSignatureChipHref('Unverified', 'repo-1'))
      .toBe('/app/admin/plugin-repositories/repo-1')
  })

  it('does not link a status the operator cannot fix by setting a key', () => {
    expect(pluginSignatureChipHref('Signed', 'repo-1')).toBeNull()
    expect(pluginSignatureChipHref('Unsigned', 'repo-1')).toBeNull()
    expect(pluginSignatureChipHref('Something-New', 'repo-1')).toBeNull()
  })

  it('does not build a link without a repository to point at', () => {
    expect(pluginSignatureChipHref('Unverified', undefined)).toBeNull()
  })
})
