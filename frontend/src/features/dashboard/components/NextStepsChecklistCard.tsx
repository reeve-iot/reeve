import { useState } from 'react'
import { Link as RouterLink } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import CardHeader from '@mui/material/CardHeader'
import Collapse from '@mui/material/Collapse'
import Divider from '@mui/material/Divider'
import IconButton from '@mui/material/IconButton'
import List from '@mui/material/List'
import ListItem from '@mui/material/ListItem'
import ListItemText from '@mui/material/ListItemText'
import MuiLink from '@mui/material/Link'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import { apiClient } from '../../../lib/api'
import { FAVOURITES_MUTATION_KEY, FAVOURITES_MUTATION_SCOPE } from '../../../lib/favouritesMutation'
import { currentSessionGeneration, isSessionGenerationStale } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { useAuthStore } from '../../auth/authStore'

const CHECKLIST_DISMISSED_KEY = 'onboarding.checklistDismissed'

const NEXT_STEPS = [
  {
    label: 'Add a second user',
    description: 'Invite a family member or housemate.',
    to: '/app/admin/users',
  },
  {
    label: 'Set up notifications',
    description: 'Get alerts when devices change state.',
    to: '/app/admin/plugins',
  },
  {
    label: 'Browse blueprints',
    description: 'Install ready-made automation templates.',
    to: '/app/blueprints',
  },
  {
    label: 'Explore the dashboard',
    description: 'Add widgets to track your devices.',
    to: '/app/dashboard',
  },
]

export interface NextStepsChecklistCardProps {
  defaultCollapsed?: boolean
}

export function NextStepsChecklistCard({ defaultCollapsed = false }: NextStepsChecklistCardProps = {}) {
  const isAuthenticated = useAuthStore((state) => state.status === 'authenticated')
  const queryClient = useQueryClient()
  const [dismissing, setDismissing] = useState(false)
  const [expanded, setExpanded] = useState(!defaultCollapsed)

  const { data: preferences } = useQuery({
    queryKey: queryKeys.userPreferences.me,
    queryFn: ({ signal }) => apiClient.users.getMyPreferences(signal),
    enabled: isAuthenticated,
    staleTime: 60_000,
  })

  const dismissMutation = useMutation({
    mutationKey: FAVOURITES_MUTATION_KEY,
    scope: FAVOURITES_MUTATION_SCOPE,
    mutationFn: async () => {
      const baseline = await queryClient.query({
        queryKey: queryKeys.userPreferences.me,
        queryFn: ({ signal }) => apiClient.users.getMyPreferences(signal),
        staleTime: 'static',
      })
      return apiClient.users.updateMyPreferences({
        favoriteDeviceIds: baseline.favoriteDeviceIds,
        customProperties: { ...baseline.customProperties, [CHECKLIST_DISMISSED_KEY]: true },
      })
    },
    onMutate: async () => {
      await queryClient.cancelQueries({ queryKey: queryKeys.userPreferences.me })
      const previous = queryClient.getQueryData<typeof preferences>(queryKeys.userPreferences.me)
      if (previous) {
        queryClient.setQueryData(queryKeys.userPreferences.me, {
          ...previous,
          customProperties: { ...previous.customProperties, [CHECKLIST_DISMISSED_KEY]: true },
        })
      }
      return { previous, sessionGeneration: currentSessionGeneration() }
    },
    onSettled: (_data, error, _vars, context) => {
      if (isSessionGenerationStale(context?.sessionGeneration)) return
      if (error !== null && context?.previous) {
        queryClient.setQueryData(queryKeys.userPreferences.me, context.previous)
      }
      void queryClient.invalidateQueries({ queryKey: queryKeys.userPreferences.me })
    },
  })

  const isDismissed =
    preferences?.customProperties?.[CHECKLIST_DISMISSED_KEY] === true

  if (!preferences || isDismissed) {
    return null
  }

  async function handleDismiss() {
    setDismissing(true)
    try {
      await dismissMutation.mutateAsync()
    } catch {
    } finally {
      setDismissing(false)
    }
  }

  return (
    <Card variant="outlined" sx={{ mb: 2 }}>
      <CardHeader
        title={
          <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>
            Next steps
          </Typography>
        }
        action={
          <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
            <Button
              size="small"
              variant="text"
              color="inherit"
              onClick={handleDismiss}
              disabled={dismissing}
              sx={{ color: 'text.secondary' }}
            >
              Dismiss
            </Button>
            <IconButton
              size="small"
              onClick={() => setExpanded((v) => !v)}
              aria-label={expanded ? 'Collapse next steps' : 'Expand next steps'}
              aria-expanded={expanded}
              sx={{ color: 'text.secondary', transform: expanded ? 'rotate(180deg)' : 'none', transition: 'transform 0.2s' }}
            >
              <ExpandMoreIcon fontSize="small" />
            </IconButton>
          </Stack>
        }
        sx={{ pb: expanded ? 0 : 1.5 }}
      />
      <Collapse in={expanded} timeout="auto" unmountOnExit>
        <Divider />
        <CardContent sx={{ pt: 1, pb: '8px !important' }}>
          <List dense disablePadding>
            {NEXT_STEPS.map((step) => (
              <ListItem key={step.to} disablePadding sx={{ py: 0.5 }}>
                <ListItemText
                  primary={
                    <MuiLink
                      component={RouterLink}
                      to={step.to}
                      underline="hover"
                      sx={{ fontWeight: 500 }}
                    >
                      {step.label}
                    </MuiLink>
                  }
                  secondary={
                    <Box component="span" sx={{ color: 'text.secondary', fontSize: '0.75rem' }}>
                      {step.description}
                    </Box>
                  }
                />
              </ListItem>
            ))}
          </List>
        </CardContent>
      </Collapse>
    </Card>
  )
}
