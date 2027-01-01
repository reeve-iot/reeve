import React, { useRef } from 'react';
import { useCustomWidgetBridge } from '../../hooks/useCustomWidgetBridge';
import type { CustomWidget } from '../../types';
import { customWidgetRuntimeUrl, useCustomWidgetManifest } from '../../../widgets/useCustomWidgetManifest';
import { Box, CircularProgress, Typography } from '@mui/material';
import { useReportRemovedTargets } from '../../../widget-sdk/react/removedTargetReport';

function manifestErrorText(error: unknown): string {
  if (error instanceof Error && error.message === 'Invalid widget manifest') return 'Invalid widget manifest';
  return 'Failed to load widget manifest';
}

interface CustomWidgetRunnerProps {
  widget: CustomWidget;
  isDesignMode?: boolean;
  readOnly?: boolean;
}

export const CustomWidgetRunner: React.FC<CustomWidgetRunnerProps> = ({ widget, isDesignMode = false, readOnly = false }) => {
  const iframeRef = useRef<HTMLIFrameElement>(null);
  const { manifest, isLoading, error, hasSource } = useCustomWidgetManifest(widget);

  const { removedDeviceIds, configKey } = useCustomWidgetBridge(iframeRef, widget.id, widget.config, manifest, isDesignMode, widget.dataBindings);
  useReportRemovedTargets(removedDeviceIds.map((targetId) => ({ kind: 'device', targetId })));

  if (!hasSource) {
    return (
      <Box sx={{ p: 2 }}>
        <Typography variant="body2" color="textSecondary">
          {readOnly
            ? 'This widget is not set up yet.'
            : 'No widget selected — open the widget configuration to pick an installed widget.'}
        </Typography>
      </Box>
    );
  }

  if (isLoading) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', height: '100%', minHeight: 100 }}>
        <CircularProgress size={24} />
      </Box>
    );
  }

  if (error) {
    return (
      <Box sx={{ p: 2, color: 'errorText.main' }}>
        <Typography variant="body2">{manifestErrorText(error)}</Typography>
      </Box>
    );
  }

  if (!manifest) return null;

  return (
    <iframe
      key={configKey}
      ref={iframeRef}
      src={customWidgetRuntimeUrl(widget)}
      sandbox="allow-scripts"
      style={{
        width: '100%',
        height: '100%',
        border: 'none',
        display: 'block'
      }}
      title={manifest.displayName}
    />
  );
};
