import { cleanup, render, screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it } from 'vitest'
import { SignatureBadge } from '../SignatureBadge'
import { PluginSignatureStatus } from '../../../contracts/generated/plugins'

afterEach(() => cleanup())

describe('SignatureBadge', () => {
  it('renders green chip for Verified status', () => {
    render(<SignatureBadge status={PluginSignatureStatus.Verified} />)
    const chip = screen.getByTestId('signature-badge-verified')
    expect(chip).toBeDefined()
    expect(chip.textContent).toBe('Verified')
  })

  it('renders tooltip with signedBy for Verified status', async () => {
    const user = setupUser()
    render(<SignatureBadge status={PluginSignatureStatus.Verified} signedBy="home-automation-project" />)
    const chip = screen.getByTestId('signature-badge-verified')
    await user.hover(chip)
    const tooltip = await screen.findByText('Verified by home-automation-project')
    expect(tooltip).toBeDefined()
  })

  it.each([
    { status: PluginSignatureStatus.Verified, badge: 'signature-badge-verified', text: /plugin files are unchanged/ },
    { status: PluginSignatureStatus.VerificationFailed, badge: 'signature-badge-failed', text: /plugin files may have been tampered with/ },
  ])('explains $badge in terms of the plugin files when nothing more is known', async ({ status, badge, text }) => {
    const user = setupUser()
    render(<SignatureBadge status={status} />)
    await user.hover(screen.getByTestId(badge))
    expect(await screen.findByText(text)).toBeDefined()
  })

  it('renders gray chip for Unsigned status', () => {
    render(<SignatureBadge status={PluginSignatureStatus.Unsigned} />)
    const chip = screen.getByTestId('signature-badge-unsigned')
    expect(chip).toBeDefined()
    expect(chip.textContent).toBe('Unsigned')
  })

  it('renders red chip for VerificationFailed status', () => {
    render(<SignatureBadge status={PluginSignatureStatus.VerificationFailed} />)
    const chip = screen.getByTestId('signature-badge-failed')
    expect(chip).toBeDefined()
    expect(chip.textContent).toBe('Verification failed')
  })

  it('renders tooltip with rejection reason for VerificationFailed status', async () => {
    const user = setupUser()
    render(<SignatureBadge status={PluginSignatureStatus.VerificationFailed} rejectionReason="signature_invalid" />)
    const chip = screen.getByTestId('signature-badge-failed')
    await user.hover(chip)
    const tooltip = await screen.findByText('Verification failed: signature_invalid')
    expect(tooltip).toBeDefined()
  })

  it('renders Unknown chip for status 0', () => {
    render(<SignatureBadge status={0} />)
    const chip = screen.getByTestId('signature-badge-unknown')
    expect(chip).toBeDefined()
    expect(chip.textContent).toBe('Unknown')
  })
})
