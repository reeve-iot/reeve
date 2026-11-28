import { memo } from 'react'
import { Link } from 'react-router-dom'
import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardActionArea from '@mui/material/CardActionArea'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import ChevronRightIcon from '@mui/icons-material/ChevronRight'
import LockOutlinedIcon from '@mui/icons-material/LockOutlined'
import { FavouriteStar } from '../../../components/FavouriteStar'
import { getCategoryIcon, getCategoryName } from '../deviceCategory'
import { DeviceControlPanel } from '../DeviceControlPanel'
import { deviceStatus } from './deviceStatus'
import { StatusDot } from './StatusDot'
import type { DeviceListCardModel } from './deviceListCardModel'
import { Timestamp } from '../../../lib/Timestamp'

const aboveLink = { position: 'relative', zIndex: 1 } as const

export const DeviceListCard = memo(function DeviceListCard({ model }: { model: DeviceListCardModel }) {
  const status = deviceStatus(model.health, model.freshness)
  return (
    <Card
      elevation={1}
      data-testid={model.testId}
      sx={{ height: '100%', display: 'flex', flexDirection: 'column', position: 'relative' }}
    >
      <Box sx={{ display: 'flex', alignItems: 'flex-start' }}>
        <CardActionArea
          component={Link}
          to={model.detailPath}
          aria-label={`Open ${model.name} detail`}
          sx={{
            flex: 1,
            minWidth: 0,
            position: 'static',
            '&::after': { content: '""', position: 'absolute', inset: 0 },
            '& .MuiCardActionArea-focusHighlight': { borderRadius: 0 },
          }}
        >
          <CardContent sx={{ pb: 1, ...aboveLink }}>
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
              <Box sx={{ color: 'text.secondary', display: 'flex', flexShrink: 0 }}>
                {getCategoryIcon(model.deviceType, { fontSize: 'small' })}
              </Box>
              <Box sx={{ minWidth: 0, flex: 1 }}>
                <Typography variant="subtitle1" sx={{ fontWeight: 700 }} color="textPrimary" noWrap>
                  {model.name}
                </Typography>
                <Typography
                  variant="caption"
                  color="textSecondary"
                  sx={{ display: 'flex', alignItems: 'center', gap: 0.5, flexWrap: 'wrap' }}
                >
                  {model.roomName ?? 'Unassigned room'}
                  {model.externalId !== null && (
                    <Tooltip title={`External id: ${model.externalId}`}>
                      <Box
                        component="span"
                        tabIndex={0}
                        sx={{
                          color: 'text.secondary',
                          fontSize: '0.65rem',
                          bgcolor: 'action.hover',
                          px: 0.5,
                          borderRadius: 0.5,
                          cursor: 'help',
                          display: 'inline-block',
                          maxWidth: '12em',
                          overflow: 'hidden',
                          textOverflow: 'ellipsis',
                          whiteSpace: 'nowrap',
                          verticalAlign: 'bottom',
                        }}
                      >
                        {model.externalId}
                      </Box>
                    </Tooltip>
                  )}
                  {' · '}{getCategoryName(model.deviceType)}
                </Typography>
              </Box>
              <ChevronRightIcon fontSize="small" sx={{ color: 'text.disabled', flexShrink: 0 }} />
            </Box>

            <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.75, mt: 1, flexWrap: 'wrap' }}>
              <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.75, minWidth: 0 }} data-testid="device-status">
                <StatusDot tone={status.tone} />
                <Typography variant="caption" color="textSecondary" noWrap>
                  {status.label}
                  {model.lastSeenAtUtc !== null && (
                    <>
                      {' · '}
                      {status.since !== null && `${status.since} `}
                      <Timestamp value={model.lastSeenAtUtc} fallback="never" />
                    </>
                  )}
                </Typography>
              </Box>
              {model.isRetired && <Chip label="Retired" size="small" color="warning" variant="outlined" />}
              {!model.canControl && (
                <Chip
                  icon={<LockOutlinedIcon />}
                  label="View only"
                  size="small"
                  color="default"
                  variant="outlined"
                  sx={{ ml: 'auto' }}
                />
              )}
            </Box>
          </CardContent>
        </CardActionArea>

        {model.favouriteDeviceId !== null && (
          <Box sx={{ flexShrink: 0, pt: 1.5, pr: 1, ...aboveLink }}>
            <FavouriteStar deviceId={model.favouriteDeviceId} deviceName={model.name} />
          </Box>
        )}
      </Box>

      {model.controlDevice && (
        <CardContent sx={{ pt: 0.5, mt: 'auto' }}>
          <Box
            sx={{
              width: model.controlDevice.deviceType === 'Camera' ? '100%' : 'fit-content',
              maxWidth: '100%',
              ...aboveLink,
            }}
          >
            <DeviceControlPanel
              device={model.controlDevice}
              compact
              collapsiblePreview
              showOfflineBadge={false}
              commandLayer={model.commandLayer}
              logicalDeviceId={model.logicalDeviceId}
            />
          </Box>
        </CardContent>
      )}
    </Card>
  )
})
