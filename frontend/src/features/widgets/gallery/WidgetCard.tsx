import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardActions from '@mui/material/CardActions'
import CardContent from '@mui/material/CardContent'
import CardMedia from '@mui/material/CardMedia'
import Chip from '@mui/material/Chip'
import Typography from '@mui/material/Typography'
import Button from '@mui/material/Button'
import DownloadDoneIcon from '@mui/icons-material/DownloadDone'
import type { WidgetGalleryItem } from '../../../contracts/generated/dashboards'
import { YankedChips } from '../../ui/YankedChips'
import { widgetSdkRefusal } from '../widgetSdk'

interface WidgetCardProps {
  item: WidgetGalleryItem
  onDetails: () => void
}

export function WidgetCard({ item, onDetails }: WidgetCardProps) {
  const refusal = widgetSdkRefusal(item.sdkCompatibility)

  return (
    <Card
      variant="outlined"
      sx={{ width: 320, minHeight: 240, display: 'flex', flexDirection: 'column' }}
      data-testid="widget-card"
    >
      {item.screenshotUrl ? (
        <CardMedia
          component="img"
          height={140}
          image={item.screenshotUrl}
          alt={`${item.name} screenshot`}
          sx={{ objectFit: 'cover', bgcolor: 'action.hover' }}
        />
      ) : (
        <Box
          sx={{
            height: 140,
            bgcolor: 'action.hover',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
          }}
        >
          <Typography variant="h4" color="textDisabled">
            {item.name.charAt(0).toUpperCase()}
          </Typography>
        </Box>
      )}
      <CardContent sx={{ flex: 1, pb: 0 }}>
        <Box sx={{ display: 'flex', alignItems: 'flex-start', justifyContent: 'space-between', mb: 0.5 }}>
          <Typography variant="subtitle2" sx={{ fontWeight: 700, flex: 1, mr: 1 }}>
            {item.name}
          </Typography>
          <Typography variant="caption" color="textSecondary" sx={{ whiteSpace: 'nowrap' }}>
            v{item.version}
          </Typography>
        </Box>

        {item.description && (
          <Typography
            variant="body2"
            color="textSecondary"
            sx={{
              mb: 0.5,
              display: '-webkit-box',
              WebkitLineClamp: 2,
              WebkitBoxOrient: 'vertical',
              overflow: 'hidden',
              fontSize: '0.75rem',
            }}
          >
            {item.description}
          </Typography>
        )}

        <Box sx={{ display: 'flex', gap: 0.5, flexWrap: 'wrap', mt: 0.5 }}>
          {item.category && (
            <Chip label={item.category} size="small" color="primary" variant="outlined" />
          )}
          {item.installedVersion && (
            <Chip
              icon={<DownloadDoneIcon />}
              label="Installed"
              size="small"
              color="success"
              variant="outlined"
            />
          )}
          {item.updateAvailable && (
            <Chip label="Update available" size="small" color="info" />
          )}
          {refusal && <Chip label={refusal.label} title={refusal.message} size="small" color="error" />}
          {item.isTampered && (
            <Chip label="Tampered" size="small" color="error" />
          )}
          {item.origin?.startsWith('index:') && (
            <Chip label={`via ${item.origin.slice('index:'.length)}`} size="small" color="secondary" variant="outlined" />
          )}
          <YankedChips {...item} />
        </Box>

        <Typography variant="caption" color="textDisabled" sx={{ display: 'block', mt: 0.5 }}>
          {item.installCount} {item.installCount === 1 ? 'install' : 'installs'}
          {item.author ? ` · by ${item.author}` : ''}
        </Typography>
      </CardContent>
      <CardActions sx={{ pt: 0 }}>
        <Button size="small" onClick={onDetails}>
          Details
        </Button>
      </CardActions>
    </Card>
  )
}
