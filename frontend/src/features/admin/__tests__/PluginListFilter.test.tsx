import { cleanup, render, screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it } from 'vitest'
import { PluginListFilter } from '../PluginListFilter'
import {
  pluginPassesFilter,
  PLUGIN_LIST_FILTER_DEFAULT,
  type PluginListFilterValue,
} from '../pluginListFilterUtils'

afterEach(() => cleanup())

interface CatalogEntry {
  pluginTypeId: string
  verified: boolean
}

const unverifiedA: CatalogEntry = { pluginTypeId: 'a1', verified: false }
const unverifiedB: CatalogEntry = { pluginTypeId: 'b1', verified: false }
const verifiedA: CatalogEntry = { pluginTypeId: 'a2', verified: true }
const verifiedB: CatalogEntry = { pluginTypeId: 'b2', verified: true }

const ALL: CatalogEntry[] = [unverifiedA, unverifiedB, verifiedA, verifiedB]

function applyFilter(entries: CatalogEntry[], filter: PluginListFilterValue): CatalogEntry[] {
  return entries.filter((e) => pluginPassesFilter(e, filter))
}

describe('pluginPassesFilter', () => {
  it('default is "all"', () => {
    expect(PLUGIN_LIST_FILTER_DEFAULT).toBe('all')
  })

  it('"all" keeps every entry', () => {
    expect(applyFilter(ALL, 'all').map((e) => e.pluginTypeId)).toEqual(ALL.map((e) => e.pluginTypeId))
  })

  it('"verified" shows only verified plugins', () => {
    const ids = applyFilter(ALL, 'verified').map((e) => e.pluginTypeId)
    expect(ids.sort()).toEqual(['a2', 'b2'].sort())
  })

  it('"verified" hides an unverified plugin', () => {
    expect(applyFilter([unverifiedA], 'verified')).toEqual([])
  })

  it('"verified" shows a verified plugin', () => {
    expect(applyFilter([verifiedA], 'verified')).toEqual([verifiedA])
  })

  it('defaults verified to false when the field is absent', () => {
    expect(pluginPassesFilter({}, 'verified')).toBe(false)
    expect(pluginPassesFilter({}, 'all')).toBe(true)
  })
})

describe('PluginListFilter dropdown', () => {
  it('renders the current value and updates on selection', async () => {
    const user = setupUser()
    let captured: PluginListFilterValue | null = null
    render(<PluginListFilter value="all" onChange={(v) => { captured = v }} />)

    const select = screen.getByLabelText(/filter plugins by verified status/i)
    await user.click(select)
    const item = await screen.findByRole('option', { name: 'Verified only' })
    await user.click(item)

    expect(captured).toBe('verified')
  })

  it('exposes exactly the All and Verified-only options (no quality tiers)', async () => {
    const user = setupUser()
    render(<PluginListFilter value="all" onChange={() => {}} />)
    await user.click(screen.getByLabelText(/filter plugins by verified status/i))

    const items = await screen.findAllByRole('option')
    const labels = items.map((i) => i.textContent ?? '')
    expect(labels).toEqual(['All', 'Verified only'])
  })
})
