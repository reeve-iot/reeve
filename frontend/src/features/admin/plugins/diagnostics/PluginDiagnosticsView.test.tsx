import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it } from 'vitest'
import { PluginDiagnosticsRenderer } from './PluginDiagnosticsView'
import type { DiagnosticsViewDescriptor } from '../../../../contracts/pluginContracts'

afterEach(() => {
  cleanup()
})

const instanceId = 'test-instance-id-12345'

function renderDescriptor(
  descriptor: DiagnosticsViewDescriptor,
  iframeAllowlist: readonly string[] = [],
) {
  return render(
    <PluginDiagnosticsRenderer
      instanceId={instanceId}
      descriptor={descriptor}
      iframeAllowlist={iframeAllowlist}
    />,
  )
}

describe('Markdown rendering', () => {
  it('renders markdown payload as formatted content', () => {
    const descriptor: DiagnosticsViewDescriptor = {
      componentKind: 'Markdown',
      payload: '**hello world**',
    }

    renderDescriptor(descriptor)

    const container = screen.getByTestId('diagnostics-view-markdown')
    expect(container).toBeDefined()
    expect(container.textContent).toContain('hello world')
  })

  it('renders a GFM table as a real <table> (not raw pipes)', () => {
    const descriptor: DiagnosticsViewDescriptor = {
      componentKind: 'Markdown',
      payload: '| Node ID | Vendor |\n| --- | --- |\n| `0xABCD` | `0x0000` |',
    }

    renderDescriptor(descriptor)

    const container = screen.getByTestId('diagnostics-view-markdown')
    expect(container.querySelector('table')).not.toBeNull()
    expect(container.querySelectorAll('th')).toHaveLength(2)
    expect(container.querySelector('table')?.textContent).toContain('Node ID')
    expect(container.textContent).not.toContain('---')
  })

  it('renders markdown with sanitization (no script injection)', () => {
    const descriptor: DiagnosticsViewDescriptor = {
      componentKind: 'Markdown',
      payload: '# Title\n\n<script>alert("xss")</script>\n\nSafe text.',
    }

    renderDescriptor(descriptor)

    const container = screen.getByTestId('diagnostics-view-markdown')
    expect(container.querySelector('script')).toBeNull()
    expect(container.textContent).toContain('Safe text')
  })
})

describe('KeyValue rendering', () => {
  it('renders key-value pairs as table rows for KeyValue kind', () => {
    const descriptor: DiagnosticsViewDescriptor = {
      componentKind: 'KeyValue',
      payload: JSON.stringify({ temperature: '23.5', humidity: '60%' }),
    }

    renderDescriptor(descriptor)

    const container = screen.getByTestId('diagnostics-view-key-value')
    expect(container).toBeDefined()
    expect(container.textContent).toContain('temperature')
    expect(container.textContent).toContain('23.5')
    expect(container.textContent).toContain('humidity')
    expect(container.textContent).toContain('60%')
  })

  it('renders key-value pairs as table rows for KeyValueTable kind', () => {
    const descriptor: DiagnosticsViewDescriptor = {
      componentKind: 'KeyValueTable',
      payload: JSON.stringify({ status: 'online', uptime: '42h' }),
    }

    renderDescriptor(descriptor)

    const container = screen.getByTestId('diagnostics-view-key-value')
    expect(container.textContent).toContain('status')
    expect(container.textContent).toContain('online')
  })

  it('shows warning for invalid JSON payload', () => {
    const descriptor: DiagnosticsViewDescriptor = {
      componentKind: 'KeyValue',
      payload: 'not-json',
    }

    renderDescriptor(descriptor)

    expect(screen.getByRole('alert')).toBeDefined()
  })
})

describe('Iframe rendering', () => {
  it('shows disabled notice when instance is NOT in the allowlist', () => {
    const descriptor: DiagnosticsViewDescriptor = {
      componentKind: 'Iframe',
      payload: 'https://example.com/plugin-ui',
    }

    renderDescriptor(descriptor, [])

    const notice = screen.getByTestId('iframe-disabled-notice')
    expect(notice).toBeDefined()
    expect(notice.textContent).toContain('Iframe view disabled for this plugin')
    expect(document.querySelector('iframe')).toBeNull()
  })

  it('renders iframe when instance IS in the allowlist', () => {
    const descriptor: DiagnosticsViewDescriptor = {
      componentKind: 'Iframe',
      payload: 'https://example.com/plugin-ui',
    }

    renderDescriptor(descriptor, [instanceId])

    const iframe = document.querySelector('iframe')
    expect(iframe).not.toBeNull()
    expect(iframe?.getAttribute('sandbox')).toBe('')
    expect(iframe?.getAttribute('sandbox')).not.toContain('allow-scripts')
    expect(iframe?.getAttribute('sandbox')).not.toContain('allow-same-origin')
  })

  it('allowlist is per-instance: allowing another instance does NOT allow this one', () => {
    const descriptor: DiagnosticsViewDescriptor = {
      componentKind: 'Iframe',
      payload: 'https://example.com/plugin-ui',
    }

    renderDescriptor(descriptor, ['other-instance-id-999'])

    const notice = screen.getByTestId('iframe-disabled-notice')
    expect(notice).toBeDefined()
    expect(document.querySelector('iframe')).toBeNull()
  })

  it('renders iframe with srcDoc for non-URL payload', () => {
    const descriptor: DiagnosticsViewDescriptor = {
      componentKind: 'Iframe',
      payload: '<html><body>Plugin content</body></html>',
    }

    renderDescriptor(descriptor, [instanceId])

    const iframe = document.querySelector('iframe')
    expect(iframe).not.toBeNull()
    expect(iframe?.getAttribute('srcdoc')).toContain('Plugin content')
    expect(iframe?.getAttribute('sandbox')).toBe('')
  })
})

describe('Unknown kind handling', () => {
  it('renders neutral fallback for unknown component kinds', () => {
    const descriptor: DiagnosticsViewDescriptor = {
      componentKind: 'SpecialFutureRenderer',
      payload: 'some payload',
    }

    renderDescriptor(descriptor)

    const alert = screen.getByRole('alert')
    expect(alert.textContent).toContain('SpecialFutureRenderer')
  })
})
