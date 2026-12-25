import { useState } from 'react'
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

  it('marks a required field with a single asterisk and names it by its label', () => {
    const text = { ...field, name: 'device', label: 'Device to identify', type: 'String', sensitive: false }
    const { container } = render(<PluginConfigFields fields={[text]} config={{ device: '' }} onChange={() => {}} />)

    expect(screen.getByRole('textbox', { name: /^Device to identify/ })).toBeRequired()
    expect(container.querySelector('label')!.textContent!.match(/\*/g)).toHaveLength(1)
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

describe('PluginConfigFields multi-line secret', () => {
  const keys = { ...field, name: 'keys', label: 'Device keys', type: 'LargeText', required: true }

  function Editable({ onChange }: { onChange: (value: string) => void }) {
    const [value, setValue] = useState('***')
    return (
      <PluginConfigFields
        fields={[keys]}
        config={{ keys: value }}
        onChange={(_name, next) => { setValue(next); onChange(next) }}
        isEditingExisting
      />
    )
  }

  it('shows a saved value as unchanged instead of the mask, and what is typed replaces all of it', async () => {
    const onChange = vi.fn()
    const user = setupUser()
    render(<Editable onChange={onChange} />)
    const box = screen.getByRole('textbox', { name: /^Device keys/ })
    expect(box).toHaveValue('')
    expect(box).not.toBeRequired()
    expect(screen.getByText(/What you type here replaces all of it/)).toBeInTheDocument()

    await user.type(box, 'ab')

    expect(box).toHaveValue('ab')
    expect(onChange).toHaveBeenLastCalledWith('ab')
    expect(screen.getByText(/What you type here replaces all of it/)).toBeInTheDocument()
  })

  it('clears a saved value on request', async () => {
    const onChange = vi.fn()
    const user = setupUser()
    render(<Editable onChange={onChange} />)

    await user.click(screen.getByRole('button', { name: 'Clear stored secret' }))

    expect(onChange).toHaveBeenCalledWith('')
  })
})
