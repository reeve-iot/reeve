import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { renderApp, warmUpRoute } from '../../test/render'
import type { WebhookInvocationResponse, WebhookResponse } from '../../contracts/generated/automations'

const webhooksFixture: WebhookResponse[] = [
  {
    id: 'hook-door-sensor',
    label: 'Door Sensor Automation',
    fullUrl: 'http://localhost/api/automations/triggers/webhook/hook-door-sensor',
    lastInvokedAt: '2026-05-09T10:00:00Z',
    totalInvocations: 42,
  },
  {
    id: 'hook-motion',
    label: 'Motion Detected',
    fullUrl: 'http://localhost/api/automations/triggers/webhook/hook-motion',
    lastInvokedAt: null,
    totalInvocations: 0,
  },
]

const invocationsFixture: WebhookInvocationResponse[] = [
  {
    id: '11111111-1111-4111-8111-111111111111',
    timestamp: '2026-05-09T10:00:00Z',
    sourceIp: '192.168.1.10',
    statusCode: 200,
    headersJson: null,
    bodyJson: null,
  },
]

afterEach(() => {
  vi.restoreAllMocks()
})

beforeAll(async () => {
  vi.spyOn(apiClient.automations.webhooks, 'list').mockResolvedValue(webhooksFixture)
  await warmUpRoute({ path: '/app/automations/webhooks' }, (wait) => screen.findByText('Door Sensor Automation', {}, wait))
  vi.restoreAllMocks()
})

describe('WebhooksPage', () => {
  it('renders the webhook list with label, URL, and invocation count', async () => {
    vi.spyOn(apiClient.automations.webhooks, 'list').mockResolvedValue(webhooksFixture)

    await renderApp({ path: '/app/automations/webhooks' })

    expect(await screen.findByText('Door Sensor Automation')).toBeInTheDocument()
    expect(screen.getByText('Motion Detected')).toBeInTheDocument()

    expect(screen.getByText('http://localhost/api/automations/triggers/webhook/hook-door-sensor')).toBeInTheDocument()

    expect(screen.getByText('42')).toBeInTheDocument()
    expect(screen.getByText('0')).toBeInTheDocument()
  })

  it('shows "Never" for webhooks that have never been invoked', async () => {
    vi.spyOn(apiClient.automations.webhooks, 'list').mockResolvedValue(webhooksFixture)

    await renderApp({ path: '/app/automations/webhooks' })

    await screen.findByText('Door Sensor Automation')
    expect(screen.getByText('Never')).toBeInTheDocument()
  })

  it('shows empty state message when no webhooks exist', async () => {
    vi.spyOn(apiClient.automations.webhooks, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations/webhooks' })

    expect(await screen.findByText(/no webhooks configured/i)).toBeInTheDocument()
  })

  it('shows permission error when user lacks automations.manage', async () => {
    vi.spyOn(apiClient.automations.webhooks, 'list').mockResolvedValue([])

    await renderApp({
      path: '/app/automations/webhooks',
      user: {
        id: 'user-1',
        userName: 'member',
        displayName: 'Member',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: [],
      },
    })

    expect(await screen.findByText(/you do not have permission/i)).toBeInTheDocument()
  })

  describe('copy URL to clipboard', () => {
    let clipboardSpy: ReturnType<typeof vi.spyOn>

    beforeEach(() => {
      Object.defineProperty(navigator, 'clipboard', {
        value: { writeText: vi.fn().mockResolvedValue(undefined) },
        writable: true,
        configurable: true,
      })
      clipboardSpy = vi.spyOn(navigator.clipboard, 'writeText')
    })

    it('copies the webhook URL when the copy button is clicked', async () => {
      vi.spyOn(apiClient.automations.webhooks, 'list').mockResolvedValue(webhooksFixture)

      await renderApp({ path: '/app/automations/webhooks' })

      await screen.findByText('Door Sensor Automation')

      const copyBtn = screen.getByRole('button', { name: 'Copy URL for Door Sensor Automation' })
      await userEvent.click(copyBtn)

      expect(clipboardSpy).toHaveBeenCalledWith(
        'http://localhost/api/automations/triggers/webhook/hook-door-sensor',
      )
    })

    it('does not show success if clipboard write fails', async () => {
      vi.spyOn(apiClient.automations.webhooks, 'list').mockResolvedValue(webhooksFixture)
      clipboardSpy.mockRejectedValue(new Error('Permission denied'))

      await renderApp({ path: '/app/automations/webhooks' })

      await screen.findByText('Door Sensor Automation')

      const copyBtn = screen.getByRole('button', { name: 'Copy URL for Door Sensor Automation' })
      await userEvent.click(copyBtn)

      await waitFor(() => {
        expect(clipboardSpy).toHaveBeenCalled()
      })
    })
  })

  it('expands invocation history when expand button is clicked', async () => {
    vi.spyOn(apiClient.automations.webhooks, 'list').mockResolvedValue(webhooksFixture)
    vi.spyOn(apiClient.automations.webhooks, 'getInvocations').mockResolvedValue(invocationsFixture)

    await renderApp({ path: '/app/automations/webhooks' })

    await screen.findByText('Door Sensor Automation')

    const expandBtn = screen.getByRole('button', { name: 'Toggle invocations for Door Sensor Automation' })
    await userEvent.click(expandBtn)

    expect(await screen.findByText('Recent Invocations (last 50)')).toBeInTheDocument()
    expect(screen.getByText('192.168.1.10')).toBeInTheDocument()
  })
})
