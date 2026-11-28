import { cleanup, render, screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it } from 'vitest'
import { PluginVerifiedBadge } from '../PluginVerifiedBadge'

afterEach(() => cleanup())

describe('PluginVerifiedBadge', () => {
  it('renders the Verified label', () => {
    render(<PluginVerifiedBadge />)
    const chip = screen.getByTestId('plugin-verified-badge')
    expect(chip).toBeDefined()
    expect(chip.textContent).toContain('Verified')
  })

  it('exposes an aria-label that explains the badge meaning', () => {
    render(<PluginVerifiedBadge />)
    const chip = screen.getByTestId('plugin-verified-badge')
    const ariaLabel = chip.getAttribute('aria-label') ?? ''
    expect(ariaLabel.toLowerCase()).toContain('verified')
    expect(ariaLabel.toLowerCase()).toContain('trusted publisher')
  })

  it('reveals the tooltip text on hover', async () => {
    const user = setupUser()
    render(<PluginVerifiedBadge />)
    const chip = screen.getByTestId('plugin-verified-badge')
    await user.hover(chip)
    const tooltip = await screen.findByText(/trusted publisher/i)
    expect(tooltip).toBeDefined()
  })

  it('renders a docs link inside the tooltip when docsHref is provided', async () => {
    const user = setupUser()
    render(<PluginVerifiedBadge docsHref="/docs/reference/plugin-distribution.md" />)
    const chip = screen.getByTestId('plugin-verified-badge')
    await user.hover(chip)
    const link = await screen.findByRole('link', { name: /how verification works/i })
    expect(link.getAttribute('href')).toBe('/docs/reference/plugin-distribution.md')
  })
})
