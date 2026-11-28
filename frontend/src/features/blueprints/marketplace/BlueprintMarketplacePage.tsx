import { useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardActions from '@mui/material/CardActions'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import FormControl from '@mui/material/FormControl'
import Grid from '@mui/material/Grid'
import InputAdornment from '@mui/material/InputAdornment'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Pagination from '@mui/material/Pagination'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import DownloadIcon from '@mui/icons-material/Download'
import FilterListIcon from '@mui/icons-material/FilterList'
import SearchIcon from '@mui/icons-material/Search'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { PageHeader } from '../../../components/PageHeader'
import { PageTabs } from '../../layout/PageTabs'
import { BLUEPRINT_TABS } from '../../layout/pageTabsConfig'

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

export function BlueprintMarketplacePage() {
  const navigate = useNavigate()

  const [search, setSearch] = useState('')
  const [debouncedSearch, setDebouncedSearch] = useDebounced('')
  const [category, setCategory] = useState('')
  const [repoId, setRepoId] = useState('')
  const [hasRecentUpdates, setHasRecentUpdates] = useState<boolean | undefined>(undefined)
  const [page, setPage] = useState(1)

  const params = {
    search: debouncedSearch || undefined,
    category: category || undefined,
    repoId: repoId || undefined,
    hasRecentUpdates: hasRecentUpdates,
    page,
    pageSize: 30,
  }

  const marketplaceQuery = useQuery({
    queryKey: queryKeys.blueprintMarketplace({ ...params }),
    queryFn: ({ signal }) => apiClient.blueprints.listMarketplace(params, signal),
  })

  const reposQuery = useQuery({
    queryKey: queryKeys.blueprintRepositories,
    queryFn: ({ signal }) => apiClient.blueprints.getRepositories(signal),
  })

  const items = marketplaceQuery.data?.items ?? []
  const totalCount = marketplaceQuery.data?.totalCount ?? 0
  const pageSize = marketplaceQuery.data?.pageSize ?? 30
  const totalPages = Math.max(1, Math.ceil(totalCount / pageSize))

  function handleSearchChange(val: string) {
    setSearch(val)
    setDebouncedSearch(val)
    setPage(1)
  }

  function handleCategoryToggle(cat: string) {
    setCategory((prev) => (prev === cat ? '' : cat))
    setPage(1)
  }

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={BLUEPRINT_TABS} ariaLabel="Blueprints sections" />
      <Box sx={{ mb: 2 }}>
        <PageHeader
          title="Blueprint marketplace"
          subtitle="Browse blueprints published by your repositories."
          primaryAction={
            <Button
              variant="outlined"
              size="small"
              onClick={() => navigate('/app/blueprints/installed')}
              startIcon={<DownloadIcon />}
            >
              Installed
            </Button>
          }
        />
      </Box>

      <Stack
        direction={{ xs: 'column', sm: 'row' }}
        spacing={2}
        sx={{ mb: 2, alignItems: 'flex-start', flexWrap: 'wrap' }}
      >
        <TextField
          size="small"
          placeholder="Search name, description, tags..."
          value={search}
          onChange={(e) => handleSearchChange(e.target.value)}
          slotProps={{
            input: {
              startAdornment: (
                <InputAdornment position="start">
                  <SearchIcon fontSize="small" />
                </InputAdornment>
              ),
            },
          }}
          sx={{ minWidth: 260 }}
        />

        <FormControl size="small" sx={{ minWidth: 180 }}>
          <InputLabel>Repository</InputLabel>
          <Select
            value={repoId}
            label="Repository"
            onChange={(e) => { setRepoId(e.target.value as string); setPage(1) }}
          >
            <MenuItem value="">All</MenuItem>
            {(reposQuery.data ?? []).map((r) => (
              <MenuItem key={r.id} value={r.id}>{r.name}</MenuItem>
            ))}
          </Select>
        </FormControl>

        <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
          <FilterListIcon fontSize="small" color="action" />
          <Chip
            label="Recently updated"
            variant={hasRecentUpdates ? 'filled' : 'outlined'}
            size="small"
            color={hasRecentUpdates ? 'primary' : 'default'}
            onClick={() => { setHasRecentUpdates((p) => p ? undefined : true); setPage(1) }}
          />
        </Stack>
      </Stack>

      {marketplaceQuery.isLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 4 }}>
          <CircularProgress />
        </Box>
      )}

      {marketplaceQuery.isError && (
        <Alert severity="error">Failed to load marketplace.</Alert>
      )}

      {!marketplaceQuery.isLoading && items.length === 0 && (
        <Alert severity="info">
          {Boolean(search) || Boolean(repoId) || Boolean(hasRecentUpdates)
            ? 'No blueprints match your filters. Try clearing the search or filters.'
            : (reposQuery.data?.length ?? 0) === 0
              ? 'No blueprint repositories configured yet. Add one under the Repositories tab to browse the marketplace.'
              : 'No blueprints available yet — your repositories may still be syncing.'}
        </Alert>
      )}

      <Grid container spacing={2} data-testid="marketplace-cards">
        {items.map((item) => (
          <Grid key={`${item.repositoryId}-${item.blueprintSlug}`} size={{ xs: 12, sm: 6, md: 4, lg: 3 }}>
            <Card variant="outlined" sx={{ height: '100%', display: 'flex', flexDirection: 'column' }}>
              <CardContent sx={{ flexGrow: 1 }}>
                <Stack
                  direction="row"
                  sx={{ justifyContent: 'space-between', alignItems: 'flex-start', mb: 0.5 }}
                >
                  <Typography variant="subtitle1" sx={{ fontWeight: 'bold' }} noWrap>
                    {item.name}
                  </Typography>
                  {item.category && (
                    <Chip
                      label={item.category}
                      size="small"
                      variant="outlined"
                      color="primary"
                      onClick={() => handleCategoryToggle(item.category!)}
                    />
                  )}
                </Stack>
                {item.description && (
                  <Typography
                    variant="body2"
                    color="textSecondary"
                    sx={{
                      mt: 0.5,
                      mb: 1,
                      WebkitLineClamp: 2,
                      display: '-webkit-box',
                      WebkitBoxOrient: 'vertical',
                      overflow: 'hidden',
                    }}
                  >
                    {item.description}
                  </Typography>
                )}
                <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap', mb: 1 }}>
                  {item.tags.slice(0, 3).map((tag) => (
                    <Chip key={tag} label={tag} size="small" variant="outlined" />
                  ))}
                  {item.origin?.startsWith('index:') && (
                    <Chip label={`via ${item.origin.slice('index:'.length)}`} size="small" color="secondary" variant="outlined" />
                  )}
                  {item.yanked && <Chip label="Yanked" size="small" color="warning" />}
                </Stack>
                <Typography variant="caption" color="textSecondary">
                  {item.installCount} install{item.installCount !== 1 ? 's' : ''}
                  {item.author ? ` · ${item.author}` : ''}
                  {' · v'}{item.version}
                </Typography>
              </CardContent>
              <CardActions>
                <Button
                  size="small"
                  onClick={() => navigate(`/app/blueprints/marketplace/${item.repositoryId}/${encodeURIComponent(item.blueprintSlug)}`)}
                >
                  View details
                </Button>
              </CardActions>
            </Card>
          </Grid>
        ))}
      </Grid>

      {totalPages > 1 && (
        <Box sx={{ display: 'flex', justifyContent: 'center', mt: 3 }}>
          <Pagination
            count={totalPages}
            page={page}
            onChange={(_, p) => setPage(p)}
            color="primary"
          />
        </Box>
      )}
    </Box>
  )
}
