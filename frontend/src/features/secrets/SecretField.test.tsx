import { screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { render } from '../../test/render'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import { server } from '../../test/server'
import { queryClient } from '../../lib/queryClient'
import { secretReferenceSchema } from '../../contracts/secretProviderContracts'
import { SecretField } from './SecretField'

describe('SecretField', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    useAuthStore.setState({ status: 'unknown', user: null })
    queryClient.removeQueries({ queryKey: ['secrets', 'providers'] })
    queryClient.removeQueries({ queryKey: ['secrets', 'policy'] })
  })

  it('matches the reference grammar for path separators and ambiguous key suffixes', () => {
    expect(secretReferenceSchema.safeParse('ref:home-vault:app/token#value@3').success).toBe(true)
    expect(secretReferenceSchema.safeParse('ref:home-vault:app#token#value').success).toBe(false)
    expect(secretReferenceSchema.safeParse('ref:home-vault:app/token#value#extra').success).toBe(false)
    expect(secretReferenceSchema.safeParse('ref:home-vault:app/token#value@v3').success).toBe(false)
    expect(secretReferenceSchema.safeParse('ref:home-vault:app/token#value@0').success).toBe(false)
    expect(secretReferenceSchema.safeParse('ref:home-vault:app/token#value@@3').success).toBe(false)
  })

  it('does not treat a key ending in @ as a stored reference', () => {
    render(<SecretField label="API token" value="ref:home-vault:app/token#value@@3" onChange={() => {}} />)

    expect(screen.getByLabelText('API token')).toBeEnabled()
    expect(screen.queryByText('A secret reference is set. You need secrets.bind to change it.')).not.toBeInTheDocument()
  })

  it('keeps value mode write-only and offers the unchanged placeholder', () => {
    render(<SecretField label="API token" value="***" onChange={() => {}} editing />)
    const field = screen.getByLabelText('API token')
    expect(field).toHaveAttribute('type', 'password')
    expect(field).toHaveAttribute('placeholder', '(unchanged)')
    expect(field).toHaveValue('')
  })

  it('clears a stored secret only through the explicit clear action', async () => {
    const user = setupUser()
    const onChange = vi.fn()
    render(<SecretField label="API token" value="***" onChange={onChange} editing />)

    await user.click(screen.getByRole('button', { name: 'Clear stored secret' }))

    expect(onChange).toHaveBeenCalledWith('')
  })

  it('shows an existing reference without allowing users lacking secrets.bind to edit it', () => {
    render(<SecretField label="API token" value="ref:home-vault:app/token#value@3" onChange={() => {}} />)
    expect(screen.getByLabelText('API token')).toBeDisabled()
    expect(screen.getByLabelText('API token')).toHaveValue('home-vault: app/token#value@3')
    expect(screen.getByText('A secret reference is set. You need secrets.bind to change it.')).toBeInTheDocument()
  })

  it('keeps a masked value unchanged when require-references arrives asynchronously', async () => {
    const onChange = vi.fn()
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    server.use(http.get('/api/secrets/providers', () => HttpResponse.json({
      providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: true, supportsVersions: true }],
      requireReferences: true,
    })))

    render(<SecretField label="API token" value="***" onChange={onChange} editing />)

    expect(await screen.findByRole('textbox', { name: 'Path' })).toBeInTheDocument()
    expect(onChange).not.toHaveBeenCalled()
  })

  it('marks the source selector required when the field is required, and not otherwise', async () => {
    queryClient.clear()
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    server.use(http.get('/api/secrets/providers', () => HttpResponse.json({
      providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: false, supportsVersions: true }],
      requireReferences: false,
    })))
    const view = render(<SecretField label="API token" value="" onChange={() => {}} required />)

    const label = await screen.findByText(/API token source/, { selector: 'label' })
    expect(label).toHaveClass('Mui-required')
    expect(label).toHaveTextContent('*')

    view.unmount()
    render(<SecretField label="API token" value="" onChange={() => {}} />)
    expect(await screen.findByText(/API token source/, { selector: 'label' })).not.toHaveClass('Mui-required')
  })

  it('submits the exact provider reference and clears stale parent values when a reference is incomplete', async () => {
    const user = setupUser()
    const onChange = vi.fn()
    queryClient.clear()
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    server.use(http.get('/api/secrets/providers', () => HttpResponse.json({
      providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: false, supportsVersions: true }],
      requireReferences: false,
    })))
    render(<SecretField label="API token" value="literal" onChange={onChange} editing />)
    await user.click((await screen.findAllByRole('combobox'))[0]!)
    await user.click(screen.getByRole('option', { name: /From a provider/i }))
    expect(onChange).toHaveBeenLastCalledWith('***')
    await user.click(screen.getAllByRole('combobox')[1]!)
    await user.click(screen.getByRole('option', { name: /home-vault/i }))
    await user.type(screen.getByLabelText('Path'), 'app/token')
    await user.type(screen.getByLabelText('Key'), 'value')
    expect(onChange).toHaveBeenLastCalledWith('ref:home-vault:app/token#value')
    await user.clear(screen.getByLabelText('Key'))
    expect(onChange).toHaveBeenLastCalledWith('***')
  })

  it('disables browsing and skips the version lookup while the reveal is switched off', async () => {
    let versionCalls = 0
    queryClient.clear()
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind'], ['Administrator'], { matterBridge: true, managedFeatures: [], secretReveal: false }))
    server.use(
      http.get('/api/secrets/providers', () => HttpResponse.json({
        providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: true, supportsVersions: true }],
        requireReferences: true,
      })),
      http.get('/api/secrets/providers/home-vault/versions', () => { versionCalls += 1; return HttpResponse.json(['2', '1']) }),
    )
    render(<SecretField label="API token" value="ref:home-vault:app/token#value" onChange={() => {}} pinVersion />)

    expect(await screen.findByRole('button', { name: 'Browse' })).toBeDisabled()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.getByLabelText('Path')).toBeEnabled()
    expect(versionCalls).toBe(0)
  })
})
