import { useId, useState, type ReactNode } from 'react'
import { Link as RouterLink } from 'react-router-dom'
import { Box, ButtonBase, Collapse, Link, Stack, Typography } from '@mui/material'
import CheckCircleOutlineIcon from '@mui/icons-material/CheckCircleOutlined'
import ErrorOutlineIcon from '@mui/icons-material/ErrorOutlined'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import InfoOutlinedIcon from '@mui/icons-material/InfoOutlined'
import WarningAmberIcon from '@mui/icons-material/WarningAmber'
import type { SystemStatusBox } from '../../contracts/systemStatusContracts'
import { systemReplicasDetailSchema, type SystemReplica } from '../../contracts/generated/ops'
import { SYSTEM_BASE_PATH } from './systemTabs'
import { boxInfo, isProblemBox } from './boxCatalog'
import { detailOf } from './detailOf'

const STATE_ICON = {
  Ok: CheckCircleOutlineIcon, Information: InfoOutlinedIcon, Attention: WarningAmberIcon, Unavailable: ErrorOutlineIcon,
} as const

const STATE_LABEL = {
  Ok: 'Healthy', Information: 'Information', Attention: 'Needs attention', Unavailable: 'Unavailable',
} as const

function ReplicaRows({ replicas }: { replicas: readonly SystemReplica[] }) {
  return (
    <Stack component="ul" spacing={0.75} sx={{ listStyle: 'none', m: 0, p: 0 }} aria-label="Replicas">
      {replicas.map((replica) => (
        <Stack key={replica.replicaId} component="li" direction="row" spacing={1} sx={{ alignItems: 'baseline', flexWrap: 'wrap', rowGap: 0.25 }}>
          <Typography variant="body2" sx={{ fontWeight: 600, overflowWrap: 'anywhere' }}>{replica.replicaId}</Typography>
          <Typography variant="body2" color="textSecondary">build {replica.build}</Typography>
          {replica.answered ? null : <Typography variant="body2" color="warningText">Did not answer</Typography>}
        </Stack>
      ))}
    </Stack>
  )
}

export function BoxLine({ box, body: tabBody }: { box: SystemStatusBox; body?: ReactNode }) {
  const info = boxInfo(box.id)
  const bodyId = useId()
  const replicas = detailOf(box, systemReplicasDetailSchema)?.replicas
  const body: ReactNode = tabBody ?? (replicas && replicas.length > 0 ? (
    <Stack spacing={1}>
      <ReplicaRows replicas={replicas} />
      <Link component={RouterLink} variant="body2" to={`${SYSTEM_BASE_PATH}/cluster`} sx={{ alignSelf: 'flex-start' }}>Open Cluster</Link>
    </Stack>
  ) : null)
  const problem = isProblemBox(box)
  const [toggled, setToggled] = useState<boolean | null>(null)
  const expanded = toggled ?? problem
  const Icon = STATE_ICON[box.state]
  const iconColour = box.state === 'Attention' ? 'warning.main' : box.state === 'Unavailable' ? 'error.main' : 'text.secondary'

  const heading = (
    <Stack direction="row" spacing={1.5} sx={{ alignItems: 'flex-start', flex: 1, minWidth: 0, textAlign: 'left' }}>
      <Icon fontSize="small" titleAccess={STATE_LABEL[box.state]} sx={{ color: iconColour, mt: 0.25, flexShrink: 0 }} />
      <Box sx={{ display: 'flex', flexWrap: 'wrap', columnGap: 1.5, rowGap: 0.25, minWidth: 0, flex: 1, alignItems: 'baseline' }}>
        <Typography component="span" variant="body2" sx={{ fontWeight: 600, minWidth: { sm: 160 } }}>{info.label}</Typography>
        <Typography component="span" variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere', flex: '1 1 12rem' }}>{box.fact}</Typography>
      </Box>
    </Stack>
  )
  const sx = { px: { xs: 2, sm: 2.5 }, py: 1.25, bgcolor: problem ? 'warning.50' : 'transparent' }

  return (
    <Box data-testid={`box-${box.id}`} data-state={box.state}>
      {body ? (
        <ButtonBase
          onClick={() => setToggled(!expanded)}
          aria-expanded={expanded}
          aria-controls={bodyId}
          sx={{ ...sx, width: '100%', display: 'flex', justifyContent: 'flex-start', alignItems: 'flex-start', borderRadius: 0 }}
        >
          {heading}
          <ExpandMoreIcon fontSize="small" sx={{ color: 'text.secondary', transform: expanded ? 'rotate(180deg)' : 'none', transition: 'transform 150ms' }} />
        </ButtonBase>
      ) : (
        <Stack direction="row" spacing={1} sx={{ ...sx, alignItems: 'flex-start' }}>
          {heading}
          {problem ? (
            <Link component={RouterLink} variant="body2" to={`${SYSTEM_BASE_PATH}/alerts?box=${info.area}`} sx={{ flexShrink: 0 }}>Alerts</Link>
          ) : null}
        </Stack>
      )}
      {body ? (
        <Collapse in={expanded} unmountOnExit>
          <Box id={bodyId} sx={{ px: { xs: 2, sm: 2.5 }, pb: 1.5, pl: { xs: 2, sm: 2.5 }, bgcolor: problem ? 'warning.50' : 'transparent' }}>
            <Box sx={{ pl: 4 }}>{body}</Box>
          </Box>
        </Collapse>
      ) : null}
    </Box>
  )
}
