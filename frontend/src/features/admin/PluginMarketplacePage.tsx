import { useMemo, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link as RouterLink, useNavigate } from 'react-router-dom'
import { isPluginUpdateAvailable } from './pluginUpdateAvailable'
import { useDebouncedSearchInput } from './useDebouncedSearchInput'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardActions from '@mui/material/CardActions'
import CardContent from '@mui/material/CardContent'
import CardMedia from '@mui/material/CardMedia'
import Checkbox from '@mui/material/Checkbox'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Divider from '@mui/material/Divider'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Pagination from '@mui/material/Pagination'
import Paper from '@mui/material/Paper'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useCanViewIntegrations, useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { CAPABILITY_SWITCHED_OFF_TITLE, CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import type { PluginMarketplaceSearchParams, PluginMarketplaceSort } from '../../contracts/pluginMarketplaceContracts'
import { pluginSignatureChip, pluginSignatureChipHref } from './pluginSignatureChip'
import { PageTabs } from '../layout/PageTabs'
import { PLUGIN_TABS } from '../layout/pageTabsConfig'
import { DeploymentBadge } from '../workloads/deployment/DeploymentBadge'
import { PageHeader } from '../../components/PageHeader'
import { pluralize } from '../../lib/plural'
import { NoPluginPoolNotice } from './NoPluginPoolNotice'
import { usePluginPoolList } from './usePluginPoolList'

const SORT_OPTIONS: { value: PluginMarketplaceSort; label: string }[] = [
  { value: 'Installs', label: 'Most installed' },
  { value: 'Updated', label: 'Recently updated' },
  { value: 'Name', label: 'Name (A-Z)' },
]

export function PluginMarketplacePage() {
  const navigate = useNavigate()
  const permissions = usePermissions()
  const canView = useCanViewIntegrations()
  const canBrowse = canView || permissions.includes('integrations.read')
  const canManage = permissions.includes('integrations.manage')
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const poolList = usePluginPoolList(canManage)

  const { value: queryInput, debounced: query, setValue: setQueryInput } = useDebouncedSearchInput('')
  const [selectedCapabilities, setSelectedCapabilities] = useState<string[]>([])
  const [author, setAuthor] = useState<string>('')
  const [sort, setSort] = useState<PluginMarketplaceSort>('Installs')
  const [page, setPage] = useState(1)

  const params: PluginMarketplaceSearchParams = useMemo(() => ({
    q: query.trim() || undefined,
    capability: selectedCapabilities.length > 0 ? selectedCapabilities : undefined,
    author: author.trim() || undefined,
    sort,
    page,
    pageSize: 30,
  }), [query, selectedCapabilities, author, sort, page])

  const searchQuery = useQuery({
    queryKey: queryKeys.pluginMarketplaceSearch({
      q: params.q,
      cap: params.capability,
      author: params.author,
      sort: params.sort,
      page: params.page,
    }),
    queryFn: ({ signal }) => apiClient.pluginMarketplace.search(params, signal),
    enabled: canBrowse,
  })

  const knownCapabilities = useMemo(() => {
    const seen = new Set<string>()
    for (const item of searchQuery.data?.items ?? []) {
      for (const cap of item.capabilities) seen.add(cap)
    }
    return Array.from(seen).sort((a, b) => a.localeCompare(b))
  }, [searchQuery.data])

  if (!canBrowse) {
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
        <Alert severity="warning" role="alert">
          The plugin marketplace requires the integrations.read, integrations.view or integrations.manage permission.
        </Alert>
      </Box>
    )
  }

  const items = searchQuery.data?.items ?? []
  const totalCount = searchQuery.data?.totalCount ?? 0
  const totalPages = Math.max(1, Math.ceil(totalCount / 30))
  const availableAuthors = searchQuery.data?.availableAuthors ?? []

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
      <Box sx={{ mb: 2 }}>
        <PageHeader
          title="Plugin marketplace"
          subtitle="Browse community plugins across all registered repositories."
          primaryAction={
            <Button variant="outlined" onClick={() => navigate('/app/admin/plugin-repositories')}>
              Manage repositories
            </Button>
          }
        />
        {pluginInstallOn ? null : <CapabilitySwitchedOffNotice sx={{ mt: 2 }} />}
        {(poolList.noPool || poolList.failed) && <NoPluginPoolNotice sx={{ mt: 2 }} failed={poolList.failed} />}
      </Box>

      <Stack direction={{ xs: 'column', md: 'row' }} spacing={3} sx={{ alignItems: 'flex-start' }}>
        <Paper sx={{ p: 2, width: { xs: '100%', md: 260 }, flexShrink: 0 }} elevation={1} aria-label="filters">
          <Typography variant="subtitle2" sx={{ fontWeight: 600, mb: 1 }}>Capability</Typography>
          <FormControl fullWidth size="small">
            <InputLabel id="capability-label">Capability</InputLabel>
            <Select
              labelId="capability-label"
              multiple
              value={selectedCapabilities}
              label="Capability"
              onChange={(e) => {
                const v = e.target.value
                setPage(1)
                setSelectedCapabilities(typeof v === 'string' ? v.split(',') : v)
              }}
              renderValue={(selected) => (selected as string[]).join(', ')}
            >
              {knownCapabilities.length === 0 ? (
                <MenuItem disabled value=""><em>No capabilities seen yet</em></MenuItem>
              ) : knownCapabilities.map((cap) => (
                <MenuItem key={cap} value={cap}>
                  <Checkbox size="small" checked={selectedCapabilities.includes(cap)} />
                  {cap}
                </MenuItem>
              ))}
            </Select>
          </FormControl>

          <Divider sx={{ my: 2 }} />

          <Typography variant="subtitle2" sx={{ fontWeight: 600, mb: 1 }}>Author</Typography>
          <FormControl fullWidth size="small">
            <InputLabel id="author-label">Author</InputLabel>
            <Select
              labelId="author-label"
              value={author}
              label="Author"
              onChange={(e) => { setPage(1); setAuthor(e.target.value) }}
            >
              <MenuItem value=""><em>Any</em></MenuItem>
              {availableAuthors.map((a) => (
                <MenuItem key={a} value={a}>{a}</MenuItem>
              ))}
            </Select>
          </FormControl>
        </Paper>

        <Box sx={{ flex: 1, minWidth: 0 }}>
          <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ mb: 2 }}>
            <TextField
              fullWidth
              size="small"
              value={queryInput}
              onChange={(e) => { setPage(1); setQueryInput(e.target.value) }}
              placeholder="Search plugins..."
              slotProps={{ htmlInput: { 'aria-label': 'plugin marketplace search' } }}
            />
            <FormControl size="small" sx={{ minWidth: 180 }}>
              <InputLabel id="sort-label">Sort</InputLabel>
              <Select
                labelId="sort-label"
                value={sort}
                label="Sort"
                onChange={(e) => { setPage(1); setSort(e.target.value as PluginMarketplaceSort) }}
              >
                {SORT_OPTIONS.map((opt) => (
                  <MenuItem key={opt.value} value={opt.value}>{opt.label}</MenuItem>
                ))}
              </Select>
            </FormControl>
          </Stack>

          {searchQuery.isLoading ? (
            <Box sx={{ display: 'flex', justifyContent: 'center', p: 4 }}>
              <CircularProgress />
            </Box>
          ) : searchQuery.error ? (
            <Alert severity="error" role="alert">{(searchQuery.error as Error).message}</Alert>
          ) : items.length === 0 ? (
            <Paper sx={{ p: 4, textAlign: 'center' }}>
              <Typography variant="body1" color="textSecondary">
                {Boolean(query) || selectedCapabilities.length > 0 || Boolean(author.trim())
                  ? 'No plugins match your filters. Try clearing the search, capability, or author.'
                  : 'No plugins available yet. Add a plugin repository under the Repositories tab to populate the marketplace.'}
              </Typography>
            </Paper>
          ) : (
            <>
              <Box sx={{
                display: 'grid',
                gridTemplateColumns: { xs: '1fr', sm: 'repeat(2, 1fr)', md: 'repeat(3, 1fr)' },
                gap: 2,
              }}>
                {items.map((item) => (
                  <MarketplaceCard
                    key={item.repositoryId}
                    item={item}
                    canManage={canManage}
                    poolBlockedReason={poolList.installBlockedReason}
                    onOpen={() => navigate(`/app/admin/plugin-marketplace/${item.repositoryId}`)}
                    onInstall={() => navigate(`/app/admin/plugin-marketplace/${item.repositoryId}?install=1`)}
                    onUpdate={() => navigate(`/app/admin/plugin-marketplace/${item.repositoryId}?update=1`)}
                  />
                ))}
              </Box>
              <Box sx={{ display: 'flex', justifyContent: 'center', mt: 3 }}>
                <Pagination
                  count={totalPages}
                  page={page}
                  onChange={(_, value) => setPage(value)}
                  color="primary"
                />
              </Box>
            </>
          )}
        </Box>
      </Stack>
    </Box>
  )
}

interface MarketplaceCardProps {
  item: import('../../contracts/generated/plugins').PluginMarketplaceItem
  canManage: boolean
  poolBlockedReason?: string
  onOpen: () => void
  onInstall: () => void
  onUpdate: () => void
}

type MarketplaceItem = MarketplaceCardProps['item']

function marketplaceActionLabel(item: MarketplaceItem, updateAvailable: boolean, busy: boolean): string {
  if (updateAvailable) return busy ? 'Opening…' : `Update to v${item.latestVersion}`
  if (item.isInstalled) return 'Installed'
  return item.installedFromRepositoryId ? 'Switch source' : 'Install'
}

function renderSignatureChip(item: MarketplaceItem) {
  const href = pluginSignatureChipHref(item.signatureStatus, item.repositoryId)
  const chip = pluginSignatureChip(item.signatureStatus)
  return (
    <Chip
      label={chip.label}
      size="small"
      color={chip.color}
      variant="outlined"
      title={chip.title}
      {...(href
        ? {
            component: RouterLink,
            to: href,
            clickable: true,
            onClick: (e: React.MouseEvent) => e.stopPropagation(),
          }
        : {})}
    />
  )
}

function renderVersionIndicator(item: MarketplaceItem, updateAvailable: boolean) {
  if (updateAvailable) {
    return (
      <Chip
        size="small"
        color="warning"
        variant="outlined"
        label={`v${item.installedVersion} → v${item.latestVersion}`}
        data-testid={`marketplace-update-${item.slug}`}
      />
    )
  }
  return <Typography variant="caption" color="textSecondary">v{item.latestVersion}</Typography>
}

export function MarketplaceCard({ item, canManage, poolBlockedReason, onOpen, onInstall, onUpdate }: MarketplaceCardProps) {
  const [busy, setBusy] = useState(false)
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const canChange = canManage && pluginInstallOn && poolBlockedReason === undefined
  const updateAvailable = item.isInstalled && isPluginUpdateAvailable(item.installedVersion, item.latestVersion)
  const actionLabel = marketplaceActionLabel(item, updateAvailable, busy)
  const actionColor = updateAvailable ? 'warning' : undefined
  const actionDisabled = updateAvailable ? !canChange || busy : !canChange || item.isInstalled
  const poolTitle = item.isInstalled && !updateAvailable ? undefined : poolBlockedReason
  const actionTitle = canManage ? (pluginInstallOn ? poolTitle : CAPABILITY_SWITCHED_OFF_TITLE) : 'Requires integrations.manage'
  const handleAction = updateAvailable ? () => { setBusy(true); onUpdate() } : onInstall

  return (
    <Card variant="outlined" data-testid={`marketplace-card-${item.slug}`}>
      {item.iconUrl && (
        <CardMedia
          component="img"
          height="120"
          image={item.iconUrl}
          alt={`${item.displayName} icon`}
          sx={{ objectFit: 'contain', bgcolor: 'background.default' }}
          loading="lazy"
        />
      )}
      <CardContent sx={{ pb: 0 }}>
        <Stack direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between', mb: 1 }}>
          <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>{item.displayName}</Typography>
          {renderSignatureChip(item)}
        </Stack>
        {item.author && (
          <Typography variant="caption" color="textSecondary">by {item.author}</Typography>
        )}
        <Typography variant="body2" color="textSecondary" sx={{ mt: 1, minHeight: 40 }}>
          {item.shortDescription ?? '(no description)'}
        </Typography>
        <Stack direction="row" spacing={0.5} sx={{ mt: 1, flexWrap: 'wrap' }}>
          {item.capabilities.slice(0, 3).map((cap) => (
            <Chip key={cap} label={cap} size="small" variant="outlined" />
          ))}
          {item.origin?.startsWith('index:') && (
            <Chip label={`via ${item.origin.slice('index:'.length)}`} size="small" color="secondary" variant="outlined" />
          )}
          {item.yanked && <Chip label="Yanked" size="small" color="warning" />}
          <DeploymentBadge deployment={item.deployment} />
        </Stack>
        <Stack direction="row" sx={{ mt: 1, alignItems: 'center', justifyContent: 'space-between' }}>
          <Typography variant="caption" color="textSecondary">{pluralize(item.installCount, 'install')}</Typography>
          {renderVersionIndicator(item, updateAvailable)}
        </Stack>
      </CardContent>
      <CardActions>
        <Button size="small" onClick={onOpen}>Details</Button>
        <Button
          size="small"
          variant="contained"
          color={actionColor}
          disabled={actionDisabled}
          onClick={handleAction}
          title={actionTitle}
        >
          {actionLabel}
        </Button>
      </CardActions>
    </Card>
  )
}
