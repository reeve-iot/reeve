import { useState } from 'react'
import { screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { render } from '../../test/render'
import { setupUser } from '../../test/userEvent'
import { PluginInstanceForm } from './PluginInstanceForm'
import type { PluginTypeResponse } from '../../contracts/generated/plugins'
import { ApiError } from '../../lib/apiErrors'

function makeType(overrides: Partial<PluginTypeResponse> = {}): PluginTypeResponse {
  return {
    pluginTypeId: 'unifi', displayName: 'UniFi', description: '', category: 'Discovery',
    instanceCount: 0, isLoaded: true, loadError: null, configurationSchema: [],
    supportsConfigFlow: false, verified: false,
    requestedPermissions: [{ code: 'http.outbound', required: true }],
    requestedDeviceTypes: [], requestedHosts: ['*'],
    requiresConsent: true,
    ...overrides,
  } as PluginTypeResponse
}

describe('PluginInstanceForm consent step', () => {
  it('asks for permissions before submitting the first instance of a type', async () => {
    const onSubmit = vi.fn()
    const user = setupUser()
    render(<PluginInstanceForm pluginType={makeType()} isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)
    await user.type(screen.getByLabelText(/display name/i), 'Home UniFi')
    await user.click(screen.getByRole('button', { name: /next/i }))
    expect(onSubmit).not.toHaveBeenCalled()
    expect(screen.getByTestId('perm-row-http.outbound')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /add & grant/i }))
    expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({
      displayName: 'Home UniFi',
      grant: expect.objectContaining({ grantedCodes: ['http.outbound'], grantedHosts: ['*'] }),
    }))
  })

  it('skips consent for a type that already has a grant', async () => {
    const onSubmit = vi.fn()
    const user = setupUser()
    render(<PluginInstanceForm pluginType={makeType({ requiresConsent: false, instanceCount: 1 })} isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)
    await user.type(screen.getByLabelText(/display name/i), 'Second')
    await user.click(screen.getByRole('button', { name: /create instance/i }))
    expect(onSubmit).toHaveBeenCalledWith(expect.not.objectContaining({ grant: expect.anything() }))
  })

  it('does not re-ask when a grant exists but no instance does', async () => {
    const onSubmit = vi.fn()
    const user = setupUser()
    render(<PluginInstanceForm pluginType={makeType({ requiresConsent: false, instanceCount: 0 })} isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)
    await user.type(screen.getByLabelText(/display name/i), 'First')
    await user.click(screen.getByRole('button', { name: /create instance/i }))
    expect(onSubmit).toHaveBeenCalledWith(expect.not.objectContaining({ grant: expect.anything() }))
  })
})

describe('PluginInstanceForm config host fields', () => {
  const hostType = makeType({
    requiresConsent: false,
    requestedHosts: ['config:OnvifHost:host', 'config:MqttUrl:url'],
    configurationSchema: [
      { name: 'OnvifHost', label: 'ONVIF address', type: 'Text', required: false, sensitive: false, defaultValue: null, description: null },
      { name: 'MqttUrl', label: 'Broker URL', type: 'Text', required: false, sensitive: false, defaultValue: null, description: null },
    ],
  })

  async function fill(onvif: string, mqtt: string) {
    const user = setupUser()
    await user.type(screen.getByLabelText(/display name/i), 'Porch')
    if (onvif) await user.type(screen.getByLabelText('ONVIF address'), onvif)
    if (mqtt) await user.type(screen.getByLabelText('Broker URL'), mqtt)
    await user.click(screen.getByRole('button', { name: /create instance/i }))
  }

  it.each([
    ['http://192.168.1.20', '', /host name or IP address/i],
    ['', 'broker.local:1883', /absolute URL/i],
  ])('refuses %s / %s before save, naming what the field expects', async (onvif, mqtt, message) => {
    const onSubmit = vi.fn()
    render(<PluginInstanceForm pluginType={hostType} isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)
    await fill(onvif, mqtt)
    expect(onSubmit).not.toHaveBeenCalled()
    expect(screen.getByText(message)).toBeInTheDocument()
  })

  it('saves values that parse in their field’s mode', async () => {
    const onSubmit = vi.fn()
    render(<PluginInstanceForm pluginType={hostType} isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)
    await fill('[[fd00::20]:8080', 'mqtts://broker.local')
    expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({
      config: expect.objectContaining({ OnvifHost: '[fd00::20]:8080', MqttUrl: 'mqtts://broker.local' }),
    }))
  })

  const refusal = new ApiError('Config field(s) have an invalid value: OnvifHost', 400, 'plugin_config_field_invalid', {
    errorCode: 'plugin_config_field_invalid',
    invalidFields: ['OnvifHost'],
  })

  it('shows the backend’s per-field refusal on that field', () => {
    render(<PluginInstanceForm pluginType={hostType} isPending={false} onCancel={() => {}} onSubmit={vi.fn()} submitError={refusal} />)
    const field = screen.getByLabelText('ONVIF address')
    expect(field).toHaveAttribute('aria-invalid', 'true')
    expect(screen.getByLabelText('Broker URL')).toHaveAttribute('aria-invalid', 'false')
  })

  it('drops the backend’s mark once the owner changes the refused value', async () => {
    function RefusingBackend() {
      const [error, setError] = useState<unknown>(undefined)
      return <PluginInstanceForm pluginType={hostType} isPending={false} onCancel={() => {}} onSubmit={() => setError(refusal)} submitError={error} />
    }
    const user = setupUser()
    render(<RefusingBackend />)
    await fill('192.168.1.20', '')
    expect(screen.getByLabelText('ONVIF address')).toHaveAttribute('aria-invalid', 'true')

    await user.type(screen.getByLabelText('ONVIF address'), '1')

    expect(screen.getByLabelText('ONVIF address')).toHaveAttribute('aria-invalid', 'false')
    expect(screen.queryByText('This value is not valid.')).not.toBeInTheDocument()
  })
})
