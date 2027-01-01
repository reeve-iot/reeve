import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardActions from '@mui/material/CardActions'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import FormControl from '@mui/material/FormControl'
import InputAdornment from '@mui/material/InputAdornment'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import Button from '@mui/material/Button'
import SearchIcon from '@mui/icons-material/Search'
import UpdateIcon from '@mui/icons-material/SystemUpdateAlt'
import WarningAmberIcon from '@mui/icons-material/WarningAmber'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { YankedChips } from '../ui/YankedChips'
import { WidgetDetailDialog } from './WidgetDetailDialog'
import { widgetSdkRefusal } from './widgetSdk'
import { PageHeader } from '../../components/PageHeader'
import { PageTabs } from '../layout/PageTabs'
import { WIDGET_TABS } from '../layout/pageTabsConfig'
import { REPOSITORY_TRUST_LABELS, repositoryTrustColor, repositoryTrustLabel } from '../../components/repositoryTrust'

function useDebounced(value: string, delay = 400) {
  const [debounced, setDebounced] = useState(value)
  const [timer, setTimer] = useState<ReturnType<typeof setTimeout> | null>(null)

  function update(next: string) {
    if (timer) clearTimeout(timer)
    const t = setTimeout(() => setDebounced(next), delay)
    setTimer(t)
  }

  return [debounced, update] as const
}

export function WidgetCatalogPage() {
  const [search, setSearch] = useState('')
  const [debouncedSearch, setDebouncedSearch] = useDebounced('')
  const [repoId, setRepoId] = useState('')
  const [trust, setTrust] = useState('')
  const [selected, setSelected] = useState<{ repoId: string; widgetId: string } | null>(null)

  const params = {
    search: debouncedSearch || undefined,
    repoId: repoId || undefined,
    trust: trust || undefined,
  }

  const widgetsQuery = useQuery({
    queryKey: queryKeys.widgets(params),
    queryFn: ({ signal }) => apiClient.widgets.listWidgets(params, signal),
  })

  const reposQuery = useQuery({
    queryKey: queryKeys.widgetRepositories,
    queryFn: ({ signal }) => apiClient.widgets.getRepositories(signal),
  })

  const widgets = widgetsQuery.data ?? []
  const repos = reposQuery.data ?? []

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={WIDGET_TABS} ariaLabel="Widgets sections" />
      <Box sx={{ mb: 3 }}>
        <PageHeader title="Widget catalog" subtitle="Widgets available to add to your dashboards." />
      </Box>

      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ mb: 3 }}>
        <TextField
          placeholder="Search widgets…"
          value={search}
          onChange={(e) => {
            setSearch(e.target.value)
            setDebouncedSearch(e.target.value)
          }}
          size="small"
          sx={{ flex: 1 }}
          slotProps={{
            input: {
              startAdornment: (
                <InputAdornment position="start">
                  <SearchIcon fontSize="small" />
                </InputAdornment>
              ),
            },
          }}
        />

        <FormControl size="small" sx={{ minWidth: 160 }}>
          <InputLabel>Repository</InputLabel>
          <Select
            value={repoId}
            label="Repository"
            onChange={(e) => setRepoId(e.target.value)}
          >
            <MenuItem value="">All</MenuItem>
            {repos.map((r) => (
              <MenuItem key={r.id} value={r.id}>
                {r.name}
              </MenuItem>
            ))}
          </Select>
        </FormControl>

        <FormControl size="small" sx={{ minWidth: 140 }}>
          <InputLabel>Trust level</InputLabel>
          <Select
            value={trust}
            label="Trust level"
            onChange={(e) => setTrust(e.target.value)}
          >
            <MenuItem value="">All</MenuItem>
            <MenuItem value="Verified">{REPOSITORY_TRUST_LABELS.Verified}</MenuItem>
            <MenuItem value="Community">{REPOSITORY_TRUST_LABELS.Community}</MenuItem>
            <MenuItem value="Local">{REPOSITORY_TRUST_LABELS.Local}</MenuItem>
          </Select>
        </FormControl>
      </Stack>

      {widgetsQuery.isError && (
        <Alert severity="error" sx={{ mb: 2 }}>
          {(widgetsQuery.error as Error).message ?? 'Failed to load widgets'}
        </Alert>
      )}

      {widgetsQuery.isLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 6 }}>
          <CircularProgress />
        </Box>
      )}

      {!widgetsQuery.isLoading && widgets.length === 0 && (
        <Box sx={{ textAlign: 'center', py: 6 }}>
          <Typography variant="body1" color="textSecondary">
            No widgets found
          </Typography>
        </Box>
      )}

      <Box
        sx={{
          display: 'grid',
          gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr', md: '1fr 1fr 1fr' },
          gap: 2,
        }}
      >
        {widgets.map((w) => {
          const refusal = widgetSdkRefusal(w.sdkCompatibility)
          return (
            <Card key={`${w.repositoryId}-${w.widgetId}`} variant="outlined">
              <CardContent>
                <Box sx={{ display: 'flex', alignItems: 'flex-start', justifyContent: 'space-between', mb: 1 }}>
                  <Typography variant="subtitle1" sx={{ fontWeight: 700, flex: 1, mr: 1 }}>
                    {w.name}
                  </Typography>
                  <Typography variant="caption" color="textSecondary" sx={{ whiteSpace: 'nowrap' }}>
                    v{w.version}
                  </Typography>
                </Box>

                {w.description && (
                  <Typography
                    variant="body2"
                    color="textSecondary"
                    sx={{
                      mb: 1,
                      display: '-webkit-box',
                      WebkitLineClamp: 2,
                      WebkitBoxOrient: 'vertical',
                      overflow: 'hidden',
                    }}
                  >
                    {w.description}
                  </Typography>
                )}

                {w.author && (
                  <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
                    by {w.author}
                  </Typography>
                )}

                <Box sx={{ display: 'flex', gap: 0.5, flexWrap: 'wrap', mb: 1 }}>
                  <Chip label={repositoryTrustLabel(w.trustLevel)} color={repositoryTrustColor(w.trustLevel)} size="small" />
                  <Chip label={w.repositoryName} size="small" variant="outlined" />
                  {w.updateAvailable && (
                    <Chip
                      icon={<UpdateIcon />}
                      label="Update available"
                      size="small"
                      color="info"
                    />
                  )}
                  <YankedChips {...w} />
                  {refusal && <Chip label={refusal.label} title={refusal.message} size="small" color="error" />}
                  {w.isTampered && (
                    <Chip
                      icon={<WarningAmberIcon />}
                      label="Tampered"
                      size="small"
                      color="error"
                    />
                  )}
                </Box>

                {w.tags.length > 0 && (
                  <Box sx={{ display: 'flex', gap: 0.5, flexWrap: 'wrap' }}>
                    {w.tags.map((tag) => (
                      <Chip key={tag} label={tag} size="small" variant="outlined" color="default" />
                    ))}
                  </Box>
                )}
              </CardContent>
              <CardActions>
                <Button
                  size="small"
                  onClick={() => setSelected({ repoId: w.repositoryId, widgetId: w.widgetId })}
                >
                  Details
                </Button>
              </CardActions>
            </Card>
          )
        })}
      </Box>

      {selected && (
        <WidgetDetailDialog
          repoId={selected.repoId}
          widgetId={selected.widgetId}
          onClose={() => setSelected(null)}
        />
      )}
    </Box>
  )
}
