import { useMemo, useState } from 'react'
import { Box, CircularProgress, Typography } from '@mui/material'
import type { CustomWidget } from '../../types'
import { useAuthStore } from '../../../auth/authStore'
import {
  customWidgetRuntimeUrl,
  useCustomWidgetManifest,
  useCustomWidgetSdkVerdict,
} from '../../../widgets/useCustomWidgetManifest'
import { widgetSdkRefusal } from '../../../widgets/widgetSdk'
import { boundDeviceIds } from '../../../widget-sdk/frame/bindings'
import { frameHostOf } from '../../../widget-sdk/frame/frameHost'
import { WidgetFrame } from '../../../widget-sdk/frame/WidgetFrame'
import { useReportRemovedTargets } from '../../../widget-sdk/react/removedTargetReport'
import { useWidgetHost } from '../../../widget-sdk/react/WidgetHostContext'
import { previewHost } from './previewHost'

function manifestErrorText(error: unknown): string {
  if (error instanceof Error && error.message === 'Invalid widget manifest') return 'Invalid widget manifest'
  return 'Failed to load widget manifest'
}

interface CustomWidgetRunnerProps {
  widget: CustomWidget
  isDesignMode?: boolean
  readOnly?: boolean
}

export function CustomWidgetRunner({ widget, isDesignMode = false, readOnly = false }: CustomWidgetRunnerProps) {
  const { manifest, isLoading, error, hasSource } = useCustomWidgetManifest(widget)
  const sdk = useCustomWidgetSdkVerdict(widget, manifest)
  const viewer = useWidgetHost()
  const liveHost = useMemo(() => frameHostOf(viewer), [viewer])
  const userId = useAuthStore((state) => state.user?.id)
  const [kept, setKept] = useState<{ userId?: string; ids: readonly string[] }>({ ids: [] })
  const removed = kept.userId === userId ? kept.ids : []
  const bound = manifest ? boundDeviceIds(manifest.dataBindings, { ...widget.config, ...widget.dataBindings }) : []
  useReportRemovedTargets(
    removed.filter((id) => bound.includes(id)).map((targetId) => ({ kind: 'device', targetId })),
  )

  if (!hasSource) {
    return (
      <Box sx={{ p: 2 }}>
        <Typography variant="body2" color="textSecondary">
          {readOnly
            ? 'This widget is not set up yet.'
            : 'No widget selected — open the widget configuration to pick an installed widget.'}
        </Typography>
      </Box>
    )
  }

  if (isLoading || sdk.isPending) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', height: '100%', minHeight: 100 }}>
        <CircularProgress size={24} />
      </Box>
    )
  }

  const readError = error ?? sdk.error
  if (readError) {
    return (
      <Box sx={{ p: 2, color: 'errorText.main' }}>
        <Typography variant="body2">{manifestErrorText(readError)}</Typography>
      </Box>
    )
  }

  if (!manifest) return null

  const refusal = widgetSdkRefusal(sdk.verdict)
  if (refusal) {
    return (
      <Box sx={{ p: 2, height: '100%', overflow: 'auto', color: 'errorText.main' }}>
        <Typography variant="subtitle2">{refusal.label}</Typography>
        <Typography variant="body2">{refusal.message}</Typography>
      </Box>
    )
  }

  return (
    <WidgetFrame
      widgetId={widget.id}
      src={customWidgetRuntimeUrl(widget)}
      manifest={manifest}
      config={widget.config}
      dataBindings={widget.dataBindings}
      host={isDesignMode ? previewHost : liveHost}
      fitHeight
      onMissing={(deviceId) =>
        setKept((previous) => {
          const ids = previous.userId === userId ? previous.ids : []
          return ids.includes(deviceId) ? previous : { userId, ids: [...ids, deviceId] }
        })
      }
    />
  )
}
