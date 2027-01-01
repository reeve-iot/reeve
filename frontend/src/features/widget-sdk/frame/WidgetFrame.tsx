import { useEffect, useLayoutEffect, useRef } from 'react'
import { useColorScheme } from '@mui/material/styles'
import { useAuthStore } from '../../auth/authStore'
import { boundDeviceIds, frameSdkVersion, type FrameBinding } from './bindings'
import type { FrameHost } from './frameHost'
import { listenForFrame } from './frameListener'
import { createFrameSession, type FrameSession, type FrameSessionOptions } from './frameSession'
import type { FrameTheme } from './messages'

export interface FrameManifest {
  displayName: string
  minSdkVersion?: string
  dataBindings: readonly FrameBinding[]
  capabilities: readonly string[]
}

interface WidgetFrameProps {
  widgetId: string
  src: string
  manifest: FrameManifest
  config: Record<string, unknown>
  dataBindings?: Record<string, unknown>
  host: FrameHost
  fitHeight?: boolean
  onMissing?: (deviceId: string) => void
  frameAttributes?: Record<`data-${string}`, string>
}

type SessionSetup = Pick<FrameSessionOptions, 'widgetId' | 'sdk' | 'config' | 'capabilities' | 'boundDeviceIds'>

interface ConnectedFrameProps {
  setup: string
  src: string
  title: string
  host: FrameHost
  fitHeight: boolean
  onMissing?: (deviceId: string) => void
  frameAttributes?: Record<`data-${string}`, string>
}

const hostKeys = new WeakMap<FrameHost, number>()
let hostCount = 0

function hostKey(host: FrameHost): number {
  const known = hostKeys.get(host)
  if (known !== undefined) return known
  hostKeys.set(host, ++hostCount)
  return hostCount
}

function ConnectedFrame({ setup, src, title, host, fitHeight, onMissing, frameAttributes }: ConnectedFrameProps) {
  const iframeRef = useRef<HTMLIFrameElement>(null)
  const sessionRef = useRef<FrameSession | null>(null)
  const missingRef = useRef(onMissing)
  const { colorScheme } = useColorScheme()
  const theme = colorScheme === 'dark' ? 'dark' : 'light'
  const themeRef = useRef<FrameTheme>(theme)

  useEffect(() => {
    missingRef.current = onMissing
  }, [onMissing])

  useLayoutEffect(() => {
    themeRef.current = theme
    sessionRef.current?.setTheme(theme)
  }, [theme])

  useLayoutEffect(() => {
    const iframe = iframeRef.current
    if (!iframe) return
    const session = createFrameSession({
      ...(JSON.parse(setup) as SessionSetup),
      host,
      theme: themeRef.current,
      onMissing: (deviceId) => missingRef.current?.(deviceId),
      onHeight: (height) => {
        if (fitHeight) iframe.style.height = `${height}px`
      },
      onTheme: (shown) => {
        iframe.style.colorScheme = shown
      },
    })
    const stopListening = listenForFrame(iframe, session.hello)
    sessionRef.current = session
    return () => {
      stopListening()
      session.close()
      sessionRef.current = null
    }
  }, [setup, host, fitHeight])

  return (
    <iframe
      {...frameAttributes}
      ref={iframeRef}
      src={src}
      sandbox="allow-scripts"
      onLoad={() => sessionRef.current?.loaded()}
      style={{ width: '100%', height: '100%', border: 'none', display: 'block' }}
      title={title}
    />
  )
}

export function WidgetFrame(props: WidgetFrameProps) {
  const { widgetId, src, manifest, config, dataBindings, host, fitHeight = false, onMissing, frameAttributes } = props
  const userId = useAuthStore((state) => state.user?.id)
  const resolved = { ...config, ...dataBindings }
  const session: SessionSetup = {
    widgetId,
    sdk: frameSdkVersion(manifest.minSdkVersion),
    config: resolved,
    capabilities: manifest.capabilities,
    boundDeviceIds: boundDeviceIds(manifest.dataBindings, resolved),
  }
  const setup = JSON.stringify(session)

  return (
    <ConnectedFrame
      key={`${userId} ${hostKey(host)} ${src} ${setup}`}
      setup={setup}
      src={src}
      title={manifest.displayName}
      host={host}
      fitHeight={fitHeight}
      onMissing={onMissing}
      frameAttributes={frameAttributes}
    />
  )
}
