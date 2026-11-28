import { useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import FormControl from '@mui/material/FormControl'
import InputAdornment from '@mui/material/InputAdornment'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Pagination from '@mui/material/Pagination'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import SearchIcon from '@mui/icons-material/Search'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { WidgetCard } from './WidgetCard'
import { PageHeader } from '../../../components/PageHeader'
import { PageTabs } from '../../layout/PageTabs'
import { WIDGET_TABS } from '../../layout/pageTabsConfig'

const CATEGORIES = ['charts', 'device-controls', 'energy', 'presence', 'status', 'other']
const PAGE_SIZE = 30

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

export function WidgetGalleryPage() {
  const navigate = useNavigate()
  const [search, setSearch] = useState('')
  const [debouncedSearch, setDebouncedSearch] = useDebounced('')
  const [category, setCategory] = useState('')
  const [repoId, setRepoId] = useState('')
  const [compatibility, setCompatibility] = useState('')
  const [page, setPage] = useState(1)

  const params = {
    search: debouncedSearch || undefined,
    category: category || undefined,
    repoId: repoId || undefined,
    compatibility: compatibility || undefined,
    page,
    pageSize: PAGE_SIZE,
  }

  const galleryQuery = useQuery({
    queryKey: queryKeys.widgetGallery(params),
    queryFn: ({ signal }) => apiClient.widgets.listGallery(params, signal),
  })

  const reposQuery = useQuery({
    queryKey: queryKeys.widgetRepositories,
    queryFn: ({ signal }) => apiClient.widgets.getRepositories(signal),
  })

  const gallery = galleryQuery.data
  const repos = reposQuery.data ?? []
  const totalPages = gallery ? Math.ceil(gallery.totalCount / PAGE_SIZE) : 0

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={WIDGET_TABS} ariaLabel="Widgets sections" />
      <Box sx={{ mb: 3 }}>
        <PageHeader
          title="Widget gallery"
          subtitle="Browse widgets published by your repositories."
          primaryAction={
            <Button variant="outlined" size="small" onClick={() => navigate('/app/widgets/installed')}>
              Installed widgets
            </Button>
          }
        />
      </Box>

      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ mb: 2 }}>
        <TextField
          placeholder="Search widgets..."
          value={search}
          onChange={(e) => {
            setSearch(e.target.value)
            setDebouncedSearch(e.target.value)
            setPage(1)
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

        <FormControl size="small" sx={{ minWidth: 140 }}>
          <InputLabel>Category</InputLabel>
          <Select
            value={category}
            label="Category"
            onChange={(e) => { setCategory(e.target.value); setPage(1) }}
          >
            <MenuItem value="">All</MenuItem>
            {CATEGORIES.map((c) => (
              <MenuItem key={c} value={c}>
                {c.charAt(0).toUpperCase() + c.slice(1).replace('-', ' ')}
              </MenuItem>
            ))}
          </Select>
        </FormControl>

        <FormControl size="small" sx={{ minWidth: 160 }}>
          <InputLabel>Repository</InputLabel>
          <Select
            value={repoId}
            label="Repository"
            onChange={(e) => { setRepoId(e.target.value); setPage(1) }}
          >
            <MenuItem value="">All</MenuItem>
            {repos.map((r) => (
              <MenuItem key={r.id} value={r.id}>
                {r.name}
              </MenuItem>
            ))}
          </Select>
        </FormControl>

        <FormControl size="small" sx={{ minWidth: 160 }}>
          <InputLabel>Compatibility</InputLabel>
          <Select
            value={compatibility}
            label="Compatibility"
            onChange={(e) => { setCompatibility(e.target.value); setPage(1) }}
          >
            <MenuItem value="">All</MenuItem>
            <MenuItem value="compatible">Compatible</MenuItem>
            <MenuItem value="needs-update">Needs update</MenuItem>
          </Select>
        </FormControl>
      </Stack>

      {(category || compatibility) && (
        <Stack direction="row" spacing={1} sx={{ mb: 2 }}>
          {category && (
            <Chip
              label={`Category: ${category}`}
              size="small"
              onDelete={() => setCategory('')}
            />
          )}
          {compatibility && (
            <Chip
              label={`Compatibility: ${compatibility}`}
              size="small"
              onDelete={() => setCompatibility('')}
            />
          )}
        </Stack>
      )}

      {galleryQuery.isError && (
        <Alert severity="error" sx={{ mb: 2 }}>
          {(galleryQuery.error as Error).message ?? 'Failed to load gallery'}
        </Alert>
      )}

      {galleryQuery.isLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 6 }}>
          <CircularProgress />
        </Box>
      )}

      {!galleryQuery.isLoading && gallery && gallery.items.length === 0 && (
        <Box sx={{ textAlign: 'center', py: 6 }}>
          <Typography variant="body1" color="textSecondary">
            No widgets found
          </Typography>
        </Box>
      )}

      <Box
        sx={{
          display: 'flex',
          flexWrap: 'wrap',
          gap: 2,
        }}
        data-testid="widget-gallery-grid"
      >
        {gallery?.items.map((item) => (
          <WidgetCard
            key={`${item.repositoryId}-${item.widgetId}`}
            item={item}
            onDetails={() =>
              navigate(`/app/widgets/gallery/${item.repositoryId}/${encodeURIComponent(item.widgetId)}`)
            }
          />
        ))}
      </Box>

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

      {gallery && (
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1, textAlign: 'center' }}>
          {gallery.totalCount} widget{gallery.totalCount !== 1 ? 's' : ''} total
        </Typography>
      )}
    </Box>
  )
}
