import { describe, expect, it, vi } from 'vitest'
import { screen } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import { PluginConfigFields } from './PluginConfigFields'

const field = {
  name: 'password', label: 'Password', type: 'Password', required: true, sensitive: true,
  defaultValue: null, description: null,
}

describe('PluginConfigFields password requirement', () => {
  it('does not make an empty required password newly required while editing an existing instance', () => {
    const { container } = render(<PluginConfigFields fields={[field]} config={{ password: '' }} onChange={() => {}} isEditingExisting />)

    expect(container.querySelector('input')).not.toBeRequired()
  })

  it('keeps required validation for a new instance', () => {
    const { container } = render(<PluginConfigFields fields={[field]} config={{ password: '' }} onChange={() => {}} />)

    expect(container.querySelector('input')).toBeRequired()
  })

  it('does not auto-pin plugin configuration references', async () => {
    const onChange = vi.fn()
    let versionsResponse!: () => void
    const receivedVersions = new Promise<void>((resolve) => { versionsResponse = resolve })
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    server.use(
      http.get('/api/secrets/providers', () => HttpResponse.json({
        providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: false, supportsVersions: true }],
        requireReferences: false,
      })),
      http.get('/api/secrets/providers/home-vault/versions', () => {
        versionsResponse()
        return HttpResponse.json(['7', '6'])
      }),
    )
    const user = setupUser()
    render(<PluginConfigFields fields={[field]} config={{ password: '' }} onChange={onChange} isEditingExisting />)

    await user.click(await screen.findByRole('combobox'))
    await user.click(screen.getByRole('option', { name: /From a provider/i }))
    await user.click(screen.getAllByRole('combobox')[1]!)
    await user.click(screen.getByRole('option', { name: /home-vault/i }))
    await user.type(screen.getByLabelText('Path'), 'app/token')
    await user.type(screen.getByLabelText('Key'), 'value')
    await receivedVersions
    await user.click(screen.getAllByRole('combobox')[2]!)
    await screen.findByRole('option', { name: '7' })
    expect(onChange).toHaveBeenCalledWith('password', 'ref:home-vault:app/token#value')
    expect(onChange).not.toHaveBeenCalledWith('password', 'ref:home-vault:app/token#value@7')
  })
})

describe('PluginConfigFields select', () => {
  const selectField = {
    name: 'mode', label: 'Mode', type: 'Select', required: true, sensitive: false, defaultValue: null, description: null,
    options: [{ value: 'a', label: 'Mode A' }, { value: 'b', label: 'Mode B' }],
  }

  it('renders a Select field as a labelled select and reports the chosen option value', async () => {
    const onChange = vi.fn()
    const user = setupUser()
    render(<PluginConfigFields fields={[selectField]} config={{ mode: 'a' }} onChange={onChange} />)

    const select = screen.getByRole('combobox', { name: /Mode/ })
    expect(select).toHaveTextContent('Mode A')
    await user.click(select)
    await user.click(screen.getByRole('option', { name: 'Mode B' }))

    expect(onChange).toHaveBeenCalledWith('mode', 'b')
  })

  it('accepts the lowercase type a manifest declares', () => {
    render(<PluginConfigFields fields={[{ ...selectField, type: 'select' }]} config={{ mode: 'b' }} onChange={() => {}} />)

    expect(screen.getByRole('combobox', { name: /Mode/ })).toHaveTextContent('Mode B')
  })

  it('keeps a stored value the plugin no longer lists visible', () => {
    render(<PluginConfigFields fields={[selectField]} config={{ mode: 'classic' }} onChange={() => {}} />)

    expect(screen.getByRole('combobox', { name: /Mode/ })).toHaveTextContent('classic')
  })
})

describe('PluginConfigFields required marker', () => {
  const text = { name: 'host', label: 'Host', type: 'Text', required: true, sensitive: false, defaultValue: null, description: null }
  const select = {
    name: 'device', label: 'Device to identify', type: 'Select', required: true, sensitive: false,
    defaultValue: null, description: null, options: [{ value: 'a', label: 'A' }],
  }

  it('marks a required text field with one asterisk and keeps it required', () => {
    render(<PluginConfigFields fields={[text]} config={{ host: '' }} onChange={() => {}} />)

    const input = screen.getByLabelText(/^Host/)
    expect(input).toBeRequired()
    expect(input.closest('.MuiFormControl-root')?.querySelector('label')?.textContent?.replace(/\s/g, '')).toBe('Host*')
  })

  it('marks a required select field with one asterisk', () => {
    render(<PluginConfigFields fields={[select]} config={{ device: '' }} onChange={() => {}} />)

    expect(screen.getByRole('combobox')).toHaveAttribute('aria-required', 'true')
    expect(document.getElementById('plugin-field-device-label')?.textContent?.replace(/\s/g, '')).toBe('Devicetoidentify*')
  })
})
