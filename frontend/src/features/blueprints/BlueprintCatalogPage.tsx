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
import ExtensionOutlinedIcon from '@mui/icons-material/ExtensionOutlined'
import { Link as RouterLink } from 'react-router-dom'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { YankedChips } from '../ui/YankedChips'
import { BindingErrorBanner } from './BindingErrorBanner'
import { BlueprintDetailDialog } from './BlueprintDetailDialog'
import { PageHeader } from '../../components/PageHeader'
import { PageTabs } from '../layout/PageTabs'
import { BLUEPRINT_TABS } from '../layout/pageTabsConfig'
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

export function BlueprintCatalogPage() {
  const [search, setSearch] = useState('')
  const [debouncedSearch, setDebouncedSearch] = useDebounced('')
  const [repoId, setRepoId] = useState('')
  const [trust, setTrust] = useState('')
  const [selected, setSelected] = useState<{ repoId: string; blueprintId: string } | null>(null)

  const params = {
    search: debouncedSearch || undefined,
    repoId: repoId || undefined,
    trust: trust || undefined,
  }

  const blueprintsQuery = useQuery({
    queryKey: queryKeys.blueprints(params),
    queryFn: ({ signal }) => apiClient.blueprints.listBlueprints(params, signal),
  })

  const reposQuery = useQuery({
    queryKey: queryKeys.blueprintRepositories,
    queryFn: ({ signal }) => apiClient.blueprints.getRepositories(signal),
  })

  const blueprints = blueprintsQuery.data ?? []
  const repos = reposQuery.data ?? []

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={BLUEPRINT_TABS} ariaLabel="Blueprints sections" />
      <Box sx={{ mb: 3 }}>
        <PageHeader title="Blueprint catalog" subtitle="Blueprints available to install into your workflows." />
      </Box>

      <BindingErrorBanner />

      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ mb: 3 }}>
        <TextField
          placeholder="Search blueprints…"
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
            slotProps={{ input: { 'aria-label': 'Repository' } }}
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
            slotProps={{ input: { 'aria-label': 'Trust level' } }}
          >
            <MenuItem value="">All</MenuItem>
            <MenuItem value="Verified">{REPOSITORY_TRUST_LABELS.Verified}</MenuItem>
            <MenuItem value="Community">{REPOSITORY_TRUST_LABELS.Community}</MenuItem>
            <MenuItem value="Local">{REPOSITORY_TRUST_LABELS.Local}</MenuItem>
          </Select>
        </FormControl>
      </Stack>

      {blueprintsQuery.isError && (
        <Alert severity="error" sx={{ mb: 2 }}>
          {(blueprintsQuery.error as Error).message ?? 'Failed to load blueprints'}
        </Alert>
      )}

      {blueprintsQuery.isLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 6 }}>
          <CircularProgress />
        </Box>
      )}

      {!blueprintsQuery.isLoading && blueprints.length === 0 && (
        <Stack spacing={1.5} sx={{ alignItems: 'center', py: 8 }}>
          <ExtensionOutlinedIcon sx={{ fontSize: 40, color: 'text.disabled' }} />
          <Typography variant="body1" color="textSecondary">
            No blueprints found
          </Typography>
          <Typography variant="body2" color="textSecondary" sx={{ textAlign: 'center', maxWidth: 420 }}>
            Adjust your search or trust filter, or add a blueprint repository to populate the catalog.
          </Typography>
          <Button
            component={RouterLink}
            to="/app/admin/blueprints/repositories"
            variant="outlined"
            size="small"
            sx={{ mt: 0.5 }}
          >
            Manage repositories
          </Button>
        </Stack>
      )}

      <Box
        sx={{
          display: 'grid',
          gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr', md: '1fr 1fr 1fr' },
          gap: 2,
        }}
      >
        {blueprints.map((bp) => (
          <Card key={`${bp.repositoryId}-${bp.blueprintId}`} variant="outlined">
            <CardContent>
              <Box sx={{ display: 'flex', alignItems: 'flex-start', justifyContent: 'space-between', mb: 1 }}>
                <Typography variant="subtitle1" sx={{ fontWeight: 700, flex: 1, mr: 1 }}>
                  {bp.name}
                </Typography>
                <Typography variant="caption" color="textSecondary" sx={{ whiteSpace: 'nowrap' }}>
                  v{bp.version}
                </Typography>
              </Box>

              {bp.description && (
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
                  {bp.description}
                </Typography>
              )}

              {bp.author && (
                <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
                  by {bp.author}
                </Typography>
              )}

              <Box sx={{ display: 'flex', gap: 0.5, flexWrap: 'wrap', mb: 1 }}>
                <Chip label={repositoryTrustLabel(bp.trustLevel)} color={repositoryTrustColor(bp.trustLevel)} size="small" />
                <Chip label={bp.repositoryName} size="small" variant="outlined" />
                {bp.updateAvailable && (
                  <Chip
                    icon={<UpdateIcon />}
                    label="Update available"
                    size="small"
                    color="info"
                  />
                )}
                <YankedChips {...bp} />
                {bp.isTampered && (
                  <Chip
                    icon={<WarningAmberIcon />}
                    label="Tampered"
                    size="small"
                    color="error"
                  />
                )}
              </Box>

              {bp.tags.length > 0 && (
                <Box sx={{ display: 'flex', gap: 0.5, flexWrap: 'wrap' }}>
                  {bp.tags.map((tag) => (
                    <Chip key={tag} label={tag} size="small" variant="outlined" color="default" />
                  ))}
                </Box>
              )}
            </CardContent>
            <CardActions>
              <Button
                size="small"
                onClick={() => setSelected({ repoId: bp.repositoryId, blueprintId: bp.blueprintId })}
              >
                Details
              </Button>
            </CardActions>
          </Card>
        ))}
      </Box>

      {selected && (
        <BlueprintDetailDialog
          repoId={selected.repoId}
          blueprintId={selected.blueprintId}
          folders={[]}
          onClose={() => setSelected(null)}
        />
      )}
    </Box>
  )
}
