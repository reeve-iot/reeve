import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it } from 'vitest'
import { PluginVerifiedBadge } from '../PluginVerifiedBadge'
import { PluginListFilter } from '../PluginListFilter'

afterEach(() => cleanup())

describe('PluginVerifiedBadge (provenance)', () => {
  it('chip is keyboard focusable', () => {
    render(<PluginVerifiedBadge />)
    const chip = screen.getByTestId('plugin-verified-badge')
    expect(chip.getAttribute('tabIndex')).toBe('0')
  })
})

describe('PluginListFilter dropdown', () => {
  it('shows the default "All" option for the current value', () => {
    render(<PluginListFilter value="all" onChange={() => {}} />)
    const visible = screen.getByRole('combobox')
    expect(visible.textContent).toContain('All')
  })

  it('is associated with a visible label via aria-labelledby', () => {
    render(<PluginListFilter value="all" onChange={() => {}} />)
    const combobox = screen.getByRole('combobox')
    const labelledBy = combobox.getAttribute('aria-labelledby')
    expect(labelledBy).toBeTruthy()
    if (labelledBy) {
      const labelEl = document.getElementById(labelledBy.split(/\s+/)[0])
      expect(labelEl?.textContent?.toLowerCase()).toContain('trust')
    }
  })
})
