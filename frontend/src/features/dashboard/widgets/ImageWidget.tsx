import { useState } from 'react'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import ImageNotSupportedIcon from '@mui/icons-material/ImageNotSupported'
import type { ImageWidget as ImageWidgetType } from '../types'

interface ImageWidgetProps {
  widget: ImageWidgetType
}

export function ImageWidget({ widget }: ImageWidgetProps) {
  const [error, setError] = useState(false)
  const [trackedUrl, setTrackedUrl] = useState(widget.url)

  if (widget.url !== trackedUrl) {
    setTrackedUrl(widget.url)
    setError(false)
  }

  if (!widget.url) {
    return (
      <Box
        sx={{
          height: '100%',
          display: 'flex',
          flexDirection: 'column',
          alignItems: 'center',
          justifyContent: 'center',
          bgcolor: 'action.hover',
          borderRadius: 1,
          p: 2,
        }}
      >
        <ImageNotSupportedIcon color="disabled" sx={{ fontSize: 40, mb: 1 }} />
        <Typography variant="caption" color="textSecondary" sx={{ textAlign: 'center' }}>
          No image configured. Edit widget to add a URL.
        </Typography>
      </Box>
    )
  }

  return (
    <Box sx={{ position: 'relative', height: '100%', borderRadius: 1, overflow: 'hidden' }}>
      <Box
        component="img"
        src={widget.url}
        onError={() => setError(true)}
        sx={{
          width: '100%',
          height: '100%',
          objectFit: 'contain',
          borderRadius: 1,
          display: 'block',
        }}
        alt={widget.label || 'Widget image'}
      />
      {error && (
        <Box
          sx={{
            position: 'absolute',
            inset: 0,
            display: 'flex',
            flexDirection: 'column',
            alignItems: 'center',
            justifyContent: 'center',
            bgcolor: 'action.hover',
            borderRadius: 1,
            p: 2,
          }}
        >
          <ImageNotSupportedIcon color="disabled" sx={{ fontSize: 40, mb: 1 }} />
          <Typography variant="caption" color="textSecondary" sx={{ textAlign: 'center' }}>
            Image failed to load
          </Typography>
        </Box>
      )}
    </Box>
  )
}
