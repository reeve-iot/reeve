import type { ElementType } from 'react'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import LightbulbOutlined from '@mui/icons-material/LightbulbOutlined'
import LockOutlined from '@mui/icons-material/LockOutlined'
import NightsStayOutlined from '@mui/icons-material/NightsStayOutlined'
import ThermostatOutlined from '@mui/icons-material/ThermostatOutlined'
import { ReeveMark } from '../../components/ReeveMark'

const INK = '#F8F4ED'
const INK_DIM = 'rgba(248,244,237,0.78)'
const BRASS = '#C9A267'

const wide = (styles: object) => ({ '@media (min-width:2200px)': styles })

const POINTS = [
  'Rooms, scenes and automations that work together',
  'Matter, Zigbee, ESPHome and more, side by side',
  'Runs on your own hardware. Nothing leaves home unless you connect it.',
]

const TILES: { icon: ElementType; label: string; detail: string; active?: boolean }[] = [
  { icon: LightbulbOutlined, label: 'Lights', detail: 'Dim, colour, schedules', active: true },
  { icon: ThermostatOutlined, label: 'Climate', detail: 'Setpoints and schedules' },
  { icon: LockOutlined, label: 'Locks', detail: 'Locked, unlocked, notified' },
  { icon: NightsStayOutlined, label: 'Scenes', detail: 'One tap, every room' },
]

export function LoginBrandPanel() {
  return (
    <Box
      component="aside"
      sx={(theme) => ({
        position: 'relative',
        overflow: 'hidden',
        display: { xs: 'none', md: 'flex' },
        alignItems: 'center',
        justifyContent: 'center',
        width: { md: '45%', lg: '50%' },
        p: { md: 6, xl: 10 },
        bgcolor: '#1B4332',
        color: INK,
        ...theme.applyStyles('dark', { bgcolor: '#0C140F' }),
      })}
    >
      <Stack sx={{ width: '100%', maxWidth: { md: 520, xl: 640 }, gap: { md: 3, xl: 4 }, ...wide({ maxWidth: 760 }) }}>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5, color: INK }}>
          <Box sx={{ display: 'flex', '& svg': { width: { md: 40, xl: 48 }, height: { md: 40, xl: 48 }, ...wide({ width: 56, height: 56 }) } }}>
            <ReeveMark size={40} />
          </Box>
          <Typography
            variant="h4"
            component="span"
            sx={{ fontFamily: '"Spectral", serif', fontWeight: 600, color: INK, fontSize: { xl: '1.5rem' }, ...wide({ fontSize: '1.75rem' }) }}
          >
            Reeve
          </Typography>
        </Box>

        <Stack spacing={2.5}>
          <Typography
            variant="h2"
            component="p"
            sx={{
              fontFamily: '"Spectral", serif',
              fontWeight: 600,
              color: INK,
              fontSize: { md: '2.25rem', xl: '3.25rem' },
              lineHeight: 1.15,
              textWrap: 'balance',
              ...wide({ fontSize: '4rem' }),
            }}
          >
            Your whole home, on hardware you own.
          </Typography>
          <Typography variant="body1" sx={{ color: INK_DIM, fontSize: { md: '1.0625rem', xl: '1.25rem' }, ...wide({ fontSize: '1.5rem' }) }}>
            Lights, heating, locks and cameras from many brands, with scenes, automations and a say over who in the
            household can do what.
          </Typography>
        </Stack>

        <Box
          aria-hidden="true"
          sx={{ display: 'grid', gridTemplateColumns: 'repeat(2, 1fr)', gap: { md: 1.5, xl: 2 }, my: { md: 1, xl: 2 } }}
        >
          {TILES.map(({ icon: Icon, label, detail, active }) => (
            <Box
              key={label}
              sx={{
                display: 'flex',
                alignItems: 'center',
                gap: 1.5,
                p: { md: 1.75, xl: 2.5 },
                ...wide({ p: 3 }),
                borderRadius: 3,
                border: '1px solid',
                borderColor: active ? BRASS : 'rgba(248,244,237,0.14)',
                bgcolor: active ? 'rgba(201,162,103,0.16)' : 'rgba(248,244,237,0.06)',
              }}
            >
              <Icon sx={{ color: active ? BRASS : INK_DIM, fontSize: { md: 26, xl: 32 }, ...wide({ fontSize: 40 }) }} />
              <Box>
                <Typography variant="body2" sx={{ color: INK, fontWeight: 600, fontSize: { xl: '1rem' }, ...wide({ fontSize: '1.25rem' }) }}>
                  {label}
                </Typography>
                <Typography variant="caption" sx={{ color: INK_DIM, fontSize: { xl: '0.875rem' }, ...wide({ fontSize: '1rem' }) }}>
                  {detail}
                </Typography>
              </Box>
            </Box>
          ))}
        </Box>

        <Stack component="ul" spacing={1.25} sx={{ pl: 0, m: 0, listStyle: 'none' }}>
          {POINTS.map((point) => (
            <Box key={point} component="li" sx={{ display: 'flex', alignItems: 'baseline', gap: 1.5 }}>
              <Box
                aria-hidden="true"
                sx={{ width: 8, height: 8, borderRadius: '50%', bgcolor: BRASS, flexShrink: 0, translate: '0 -1px' }}
              />
              <Typography variant="body2" sx={{ color: INK_DIM, textWrap: 'pretty', fontSize: { md: '0.9375rem', xl: '1.0625rem' }, ...wide({ fontSize: '1.25rem' }) }}>
                {point}
              </Typography>
            </Box>
          ))}
        </Stack>
      </Stack>
    </Box>
  )
}
