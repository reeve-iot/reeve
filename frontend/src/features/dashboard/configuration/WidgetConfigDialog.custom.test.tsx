import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { render } from '../../../test/render'
import { queryClient } from '../../../lib/queryClient'
import { apiClient } from '../../../lib/api'
import { WidgetConfigDialog } from './WidgetConfigDialog'
import type { CustomWidget } from '../types'
import { TOO_OLD_MESSAGE, tooOld } from '../../../test/widgetSdk'

const emptyCustomWidget: CustomWidget = {
  id: 'w1',
  type: 'custom',
  label: 'Custom Widget',
  config: {},
  dataBindings: {},
}

const installed = [
  {
    installationId: '11111111-1111-1111-1111-111111111111',
    repositoryId: '22222222-2222-2222-2222-222222222222',
    widgetId: 'light-group',
    displayName: 'Room Light Group',
    installedVersion: '1.0.0',
  },
]

beforeEach(() => {
  queryClient.clear()
  vi.restoreAllMocks()
  vi.spyOn(apiClient.widgets, 'getInstalledChoices').mockResolvedValue(installed)
  vi.spyOn(apiClient.widgets, 'getInstalledManifest').mockResolvedValue({
    id: 'light-group',
    version: '1.0.0',
    displayName: 'Room Light Group',
    category: 'Lighting',
    entry: 'widget.js',
    configSchema: {
      type: 'object',
      properties: { title: { type: 'string', title: 'Title', default: 'Lights' } },
    },
    dataBindings: [{ name: 'lights', type: 'DeviceList', required: true }],
    capabilities: ['realtime', 'action-execute'],
    minPlatformVersion: '2.1.0',
  })
})

describe('WidgetConfigDialog — custom widget', () => {
  it('renders the widget source controls when no manifest has been loaded yet', async () => {
    render(<WidgetConfigDialog open widget={emptyCustomWidget} onClose={() => {}} onSave={() => {}} />)

    expect(await screen.findByTestId('custom-widget-source')).toBeInTheDocument()
    expect(screen.queryByLabelText(/widget url/i)).not.toBeInTheDocument()
  })

  it('offers the installed widgets as a source and stores the installation reference on save', async () => {
    const onSave = vi.fn()
    const user = setupUser()
    render(<WidgetConfigDialog open widget={emptyCustomWidget} onClose={() => {}} onSave={onSave} />)

    await user.click(within(await screen.findByTestId('custom-widget-source')).getByRole('combobox'))
    await user.click(await screen.findByRole('option', { name: /Room Light Group/i }))

    await waitFor(() => expect(screen.getByRole('button', { name: /save changes/i })).toBeEnabled())
    await user.click(screen.getByRole('button', { name: /save changes/i }))

    expect(onSave).toHaveBeenCalledWith(
      expect.objectContaining({
        type: 'custom',
        installationId: installed[0].installationId,
        repositoryId: installed[0].repositoryId,
        catalogWidgetId: 'light-group',
      }),
    )
  })

  it('renders the manifest-driven config form once a source is selected', async () => {
    const user = setupUser()
    render(<WidgetConfigDialog open widget={emptyCustomWidget} onClose={() => {}} onSave={() => {}} />)

    await user.click(within(await screen.findByTestId('custom-widget-source')).getByRole('combobox'))
    await user.click(await screen.findByRole('option', { name: /Room Light Group/i }))

    expect(await screen.findByLabelText(/title/i)).toBeInTheDocument()
  })

  it('says why a widget does not fit and offers no preview of it', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalledChoices').mockResolvedValue([{ ...installed[0], sdkCompatibility: tooOld }])
    const user = setupUser()
    render(<WidgetConfigDialog open widget={emptyCustomWidget} onClose={() => {}} onSave={() => {}} />)

    await user.click(within(await screen.findByTestId('custom-widget-source')).getByRole('combobox'))
    await user.click(await screen.findByRole('option', { name: /Room Light Group v1\.0\.0 — Needs a newer Reeve backend/ }))

    expect(await screen.findByText(TOO_OLD_MESSAGE)).toBeInTheDocument()
    expect(await screen.findByLabelText(/title/i)).toBeInTheDocument()
    expect(screen.getByRole('switch', { name: 'Preview' })).toBeDisabled()
  })
})
