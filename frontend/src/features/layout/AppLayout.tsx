import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { Link as RouterLink, Navigate, Outlet, useLocation, useNavigate } from 'react-router-dom'
import AppBar from '@mui/material/AppBar'
import Avatar from '@mui/material/Avatar'
import Backdrop from '@mui/material/Backdrop'
import Badge from '@mui/material/Badge'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Collapse from '@mui/material/Collapse'
import Divider from '@mui/material/Divider'
import Drawer from '@mui/material/Drawer'
import IconButton from '@mui/material/IconButton'
import List from '@mui/material/List'
import ListItemButton from '@mui/material/ListItemButton'
import ListItemIcon from '@mui/material/ListItemIcon'
import ListItemText from '@mui/material/ListItemText'
import GlobalStyles from '@mui/material/GlobalStyles'
import Toolbar from '@mui/material/Toolbar'
import useMediaQuery from '@mui/material/useMediaQuery'
import Typography from '@mui/material/Typography'
import ExpandLessIcon from '@mui/icons-material/ExpandLess'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import LogoutIcon from '@mui/icons-material/Logout'
import MenuIcon from '@mui/icons-material/Menu'
import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { BELOW_OVERLAYS_TOAST_SX } from '../../lib/toastLayer'
import type { ClientFeatureFlags } from '../../contracts/generated/identity'
import { useAuthStore } from '../auth/authStore'
import { endSession } from '../auth/endSession'
import { filterNavByMode, mergePluginNavGroup, type NavigationItem } from './pluginNav'
import { dashboardItem, navigationGroups } from './navConfig'
import { useDeviceRealtimeSync, type AutomationNotification } from '../devices/useDeviceRealtimeSync'
import { useAttention } from '../alerts/useAttention'
import { AlertBubble } from '../alerts/AlertBubble'
import { canSeeSystemPage } from '../system/systemTabs'
import { BasicBottomNav } from './BasicBottomNav'
import { ConnectionLine } from './ConnectionLine'
import { BOTTOM_NAV_SPACE } from './bottomNavSpace'
import { CriticalBanner } from './CriticalBanner'
import { useDeepLinkConsumesCriticalLanding } from '../home/criticalLanding'
import { POST_AUTH_LANDING_PATH } from '../auth/postAuthLanding'
import { OnboardingMount } from '../onboarding/OnboardingMount'
import Snackbar from '@mui/material/Snackbar'
import Alert from '@mui/material/Alert'
import { PageHeaderRegistryContext } from '../../components/pageHeaderRegistry'
import { ReeveMark } from '../../components/ReeveMark'
import { ThemeModeToggle } from '../../components/ThemeModeToggle'
import { ViewModeToggle } from '../../components/ViewModeToggle'
import { useViewMode } from '../viewMode/useViewMode'
import { SEVERITY_TONE } from '../alerts/severity'
import type { ViewMode } from '../viewMode/viewMode'
import { BasicEnergyOverview } from '../energy/BasicEnergyOverview'
import { CameraEventMedia } from '../devices/camera/CameraEventMedia'

const DRAWER_WIDTH = 280
const SYSTEM_STATUS_PATH = '/app/system'
const BANNER_OFFSET = 'var(--reeve-banner-height, 0px)'
const SIDEBAR_EXPANDED_STORAGE_KEY = 'sidebar.expanded'
const BOTTOM_NAV_PATHS = ['/app', '/app/scenes', '/app/automations', '/app/energy']

const SIDEBAR_BG_LIGHT = '#1B4332'
const SIDEBAR_BG_DARK = '#0C140F'
const SIDEBAR_INK_LIGHT = '#F8F4ED'
const SIDEBAR_INK_DARK = '#E7EFE8'
const SIDEBAR_BRASS = '#C9A267'

function userCanSeeItem(
  item: NavigationItem,
  permissions: readonly string[],
  features: ClientFeatureFlags | undefined,
): boolean {
  if (item.requiredFeature && !(features?.[item.requiredFeature] ?? false)) return false
  if (!item.requiredPermissions || item.requiredPermissions.length === 0) return true
  return item.requiredPermissions.some((p) => permissions.includes(p))
}

function isItemActive(pathname: string, item: NavigationItem): boolean {
  if (item.exact) return pathname === item.to
  const candidates = item.matchPaths ?? [item.to]
  return candidates.some((path) => pathname === path || pathname.startsWith(`${path}/`))
}

function loadExpandedFromStorage(): Record<string, boolean> {
  if (typeof window === 'undefined') return {}
  try {
    const raw = window.localStorage.getItem(SIDEBAR_EXPANDED_STORAGE_KEY)
    if (!raw) return {}
    const parsed = JSON.parse(raw)
    return typeof parsed === 'object' && parsed !== null ? parsed : {}
  } catch {
    return {}
  }
}

function saveExpandedToStorage(state: Record<string, boolean>) {
  if (typeof window === 'undefined') return
  try {
    window.localStorage.setItem(SIDEBAR_EXPANDED_STORAGE_KEY, JSON.stringify(state))
  } catch {
  }
}

const DEFAULT_EXPANDED_GROUPS = new Set<string>(['Home control'])
function defaultGroupExpanded(label: string): boolean {
  return DEFAULT_EXPANDED_GROUPS.has(label)
}

function getInitials(name?: string): string {
  if (!name) return '?'
  return name
    .split(' ')
    .map((part) => part[0])
    .join('')
    .toUpperCase()
    .slice(0, 2)
}

function resolvePageTitle(pathname: string, viewMode: ViewMode): string | null {
  const basicOnlyPaths = new Set(
    navigationGroups.flatMap((group) => group.items.filter((i) => i.basicOnly).map((i) => i.to)),
  )
  const candidates: Array<{ path: string; label: string }> = [
    { path: dashboardItem.to, label: dashboardItem.label },
    ...navigationGroups.flatMap((group) =>
      group.items
        .filter((item) => !item.basicOnly)
        .flatMap((item) => [
          { path: item.to, label: item.label },
          ...(item.matchPaths ?? []).map((p) => ({ path: p, label: item.label })),
        ]),
    ),
  ]
  if (viewMode === 'basic' && basicOnlyPaths.has(pathname)) return null

  let best: { path: string; label: string } | null = null
  for (const candidate of candidates) {
    if (pathname === candidate.path || pathname.startsWith(candidate.path + '/')) {
      if (!best || candidate.path.length > best.path.length) best = candidate
    }
  }
  return best?.label ?? 'Reeve'
}

const visuallyHiddenSx = {
  position: 'absolute',
  width: '1px',
  height: '1px',
  padding: 0,
  margin: -1,
  overflow: 'hidden',
  clip: 'rect(0 0 0 0)',
  whiteSpace: 'nowrap',
  border: 0,
} as const

export function BasicEnergyRoute() {
  const { mode } = useViewMode({ navGroups: navigationGroups, dashboardItem })
  if (mode === 'advanced') return <Navigate to={dashboardItem.to} replace />
  return <BasicEnergyOverview />
}

type NavGroup = ReturnType<typeof filterNavByMode>[number]

function syncDrawerFocus(
  mobileOpen: boolean,
  openedByMore: { current: boolean },
  moreRef: { current: HTMLButtonElement | null },
) {
  if (mobileOpen) {
    if (openedByMore.current) document.querySelector<HTMLElement>('#mobile-nav-drawer nav a')?.focus({ preventScroll: true })
    return
  }
  if (openedByMore.current) moreRef.current?.focus({ preventScroll: true })
  openedByMore.current = false
}

function computeVisibleGroups(
  viewMode: ViewMode,
  permissions: readonly string[],
  features: ClientFeatureFlags | undefined,
  pluginNavEntries: Parameters<typeof mergePluginNavGroup>[1],
): NavGroup[] {
  const staticVisible = filterNavByMode(navigationGroups, viewMode)
    .map((group) => ({
      ...group,
      items: group.items.filter((item) => userCanSeeItem(item, permissions, features)),
    }))
    .filter((group) => group.items.length > 0)
  return filterNavByMode(
    mergePluginNavGroup(staticVisible, pluginNavEntries, permissions),
    viewMode,
  )
}

function basicNavRank(to: string): number {
  if (to === '/app') return 0
  return to === dashboardItem.to ? 1 : 2
}

function computeBasicNavItems(
  viewMode: ViewMode,
  visibleGroups: NavGroup[],
  dashboardVisible: boolean,
): NavigationItem[] {
  if (viewMode !== 'basic') return []
  const items = visibleGroups.flatMap((group) => group.items)
  if (dashboardVisible) items.push(dashboardItem)
  return items.sort((a, b) => basicNavRank(a.to) - basicNavRank(b.to))
}

function findActiveGroupLabel(visibleGroups: NavGroup[], pathname: string): string | null {
  const match = visibleGroups.find((group) =>
    group.items.some((item) => isItemActive(pathname, item)))
  return match?.label ?? null
}

function navItemIcon(item: NavigationItem, attention: ReturnType<typeof useAttention>) {
  const showSystemBadge = item.to === SYSTEM_STATUS_PATH && attention.count > 0
  return showSystemBadge ? (
    <Badge
      color={attention.worst ? SEVERITY_TONE[attention.worst] : 'error'}
      badgeContent={attention.count}
      max={99}
      overlap="circular"
      data-testid="system-sidebar-badge"
    >
      {item.icon}
    </Badge>
  ) : (
    item.icon
  )
}

function renderNavGroup(
  group: NavGroup,
  expanded: boolean,
  onToggle: () => void,
  renderItem: (item: NavigationItem, opts?: { indent?: boolean }) => ReactNode,
) {
  return (
    <Box key={group.label}>
      <ListItemButton
        onClick={onToggle}
        sx={{
          borderRadius: 2,
          mx: 1,
          mt: 1.5,
          mb: 0.25,
          '&:hover': { bgcolor: 'rgba(255,255,255,0.06)' },
        }}
      >
        <ListItemText
          primary={group.label}
          slotProps={{
            primary: {
              variant: 'overline',
              sx: {
                color: SIDEBAR_BRASS,
                opacity: 0.85,
                fontWeight: 700,
                letterSpacing: '0.08em',
                fontSize: '0.7rem',
              },
            },
          }}
        />
        {expanded ? (
          <ExpandLessIcon fontSize="small" sx={{ color: 'inherit', opacity: 0.5 }} />
        ) : (
          <ExpandMoreIcon fontSize="small" sx={{ color: 'inherit', opacity: 0.5 }} />
        )}
      </ListItemButton>
      <Collapse in={expanded} timeout="auto" unmountOnExit>
        <List disablePadding>
          {group.items.map((item) => renderItem(item, { indent: true }))}
        </List>
      </Collapse>
    </Box>
  )
}

function automationAlertSeverity(level: AutomationNotification['level']): 'success' | 'warning' | 'error' | 'info' {
  if (level === 'success') return 'success'
  if (level === 'warning') return 'warning'
  if (level === 'error') return 'error'
  return 'info'
}

function automationAlert(notification: AutomationNotification, onClose: () => void) {
  return (
    <Alert severity={automationAlertSeverity(notification.level)} onClose={onClose}>
      {notification.title ? (
        <strong>{notification.title}: </strong>
      ) : null}
      {notification.message}
      {notification.cameraMedia ? (
        <CameraEventMedia media={notification.cameraMedia} />
      ) : null}
    </Alert>
  )
}

export function AppLayout() {
  const user = useAuthStore((state) => state.user)
  const navigate = useNavigate()
  const location = useLocation()
  const [isLoggingOut, setIsLoggingOut] = useState(false)
  const [mobileOpen, setMobileOpen] = useState(false)

  const [automationNotification, setAutomationNotification] = useState<AutomationNotification | null>(null)
  useEffect(() => {
    function handleNotification(e: Event) {
      const event = e as CustomEvent<AutomationNotification>
      setAutomationNotification(event.detail)
    }
    window.addEventListener('reeve:notification', handleNotification)
    return () => window.removeEventListener('reeve:notification', handleNotification)
  }, [])

  useEffect(() => {
    if (!mobileOpen) return
    function handleKeyDown(e: KeyboardEvent) {
      if (e.key === 'Escape') setMobileOpen(false)
    }
    document.addEventListener('keydown', handleKeyDown)
    return () => document.removeEventListener('keydown', handleKeyDown)
  }, [mobileOpen])

  const moreRef = useRef<HTMLButtonElement>(null)
  const openedByMore = useRef(false)
  useEffect(() => {
    syncDrawerFocus(mobileOpen, openedByMore, moreRef)
  }, [mobileOpen])

  const focusMainAfter = useRef<string | null>(null)
  useEffect(() => {
    if (focusMainAfter.current === null || focusMainAfter.current === location.key) return
    focusMainAfter.current = null
    document.getElementById('main-content')?.focus({ preventScroll: true })
  }, [location.key])

  useDeviceRealtimeSync()
  useDeepLinkConsumesCriticalLanding(POST_AUTH_LANDING_PATH)

  const permissions = useMemo(() => user?.permissions ?? [], [user?.permissions])
  const canManageIntegrations = permissions.includes('integrations.manage')
  const canSeeSystem = canSeeSystemPage(permissions)
  const attention = useAttention({ enabled: canSeeSystem })
  const wideLayout = useMediaQuery((theme) => theme.breakpoints.up('lg'))
  const features = user?.features ?? undefined

  const pluginNavQuery = useQuery({
    queryKey: queryKeys.pluginNavigation,
    queryFn: ({ signal }) => apiClient.plugins.getNavigation(signal),
    enabled: canManageIntegrations,
    staleTime: 60_000,
  })
  const pluginNavEntries = useMemo(() => pluginNavQuery.data ?? [], [pluginNavQuery.data])

  const { mode: viewMode } = useViewMode({ navGroups: navigationGroups, dashboardItem })

  const visibleGroups = useMemo(
    () => computeVisibleGroups(viewMode, permissions, features, pluginNavEntries),
    [permissions, features, pluginNavEntries, viewMode],
  )

  const dashboardVisible = userCanSeeItem(dashboardItem, permissions, features)

  const basicNavItems = useMemo(
    () => computeBasicNavItems(viewMode, visibleGroups, dashboardVisible),
    [viewMode, visibleGroups, dashboardVisible],
  )

  const phone = useMediaQuery((theme) => theme.breakpoints.down('sm'), { noSsr: true })
  const bottomNavItems = useMemo(
    () => BOTTOM_NAV_PATHS.flatMap((to) => basicNavItems.filter((item) => item.to === to).slice(0, 1)),
    [basicNavItems],
  )
  const bottomNavShown = phone && viewMode === 'basic'

  const activeGroupLabel = useMemo(
    () => findActiveGroupLabel(visibleGroups, location.pathname),
    [location.pathname, visibleGroups],
  )

  const [userExpanded, setUserExpanded] = useState<Record<string, boolean>>(loadExpandedFromStorage)

  const groupDefaultExpanded = useCallback(
    (label: string) => (viewMode === 'basic' ? true : defaultGroupExpanded(label)),
    [viewMode],
  )

  const toggleGroup = useCallback((label: string) => {
    setUserExpanded((prev) => {
      const next = { ...prev, [label]: !(prev[label] ?? groupDefaultExpanded(label)) }
      saveExpandedToStorage(next)
      return next
    })
  }, [groupDefaultExpanded])

  function isGroupExpanded(label: string): boolean {
    if (label === activeGroupLabel) return true
    return userExpanded[label] ?? groupDefaultExpanded(label)
  }

  async function handleLogout() {
    setIsLoggingOut(true)

    try {
      await apiClient.auth.logout().catch(() => undefined)
    } finally {
      endSession()
      void navigate('/login', { replace: true })
      setIsLoggingOut(false)
    }
  }

  const [pageHeaderCount, setPageHeaderCount] = useState(0)
  const registerPageHeader = useCallback(() => {
    setPageHeaderCount((n) => n + 1)
    return () => setPageHeaderCount((n) => n - 1)
  }, [])
  const pageTitle = pageHeaderCount > 0 ? null : resolvePageTitle(location.pathname, viewMode)
  const bellShown = canSeeSystem && viewMode === 'advanced'

  const displayName = user?.displayName
  const subtitle = user?.email ?? user?.userName
  const roles = user?.roles.join(' · ') ?? ''

  function renderNavItem(item: NavigationItem, opts: { indent?: boolean } = {}) {
    const active = isItemActive(location.pathname, item)
    const iconNode = navItemIcon(item, attention)
    return (
      <ListItemButton
        key={item.to}
        component={RouterLink}
        to={item.to}
        onClick={() => {
          if (openedByMore.current) {
            openedByMore.current = false
            focusMainAfter.current = location.key
          }
          setMobileOpen(false)
        }}
        className={active ? 'active' : undefined}
        sx={{
          borderRadius: 2,
          mx: 1,
          my: 0.25,
          minHeight: { xs: 44, lg: 36 },
          pl: opts.indent ? 3.5 : 2,
          color: 'inherit',
          '&.active': {
            bgcolor: `${SIDEBAR_BRASS}2E`,
            color: SIDEBAR_BRASS,
            '& .MuiListItemIcon-root': {
              color: SIDEBAR_BRASS,
            },
            '& .MuiListItemText-primary': {
              fontWeight: 700,
            },
          },
          '&:hover': {
            bgcolor: 'rgba(255,255,255,0.08)',
          },
        }}
      >
        <ListItemIcon sx={{ minWidth: 36, color: 'inherit', opacity: 0.7 }}>{iconNode}</ListItemIcon>
        <ListItemText
          primary={item.label}
          slotProps={{
            primary: {
              variant: 'body2',
              sx: { fontWeight: 500 },
            },
          }}
        />
      </ListItemButton>
    )
  }

  return (
    <>
    <GlobalStyles styles={{ ':root': { '--reeve-bottom-nav-height': bottomNavShown ? BOTTOM_NAV_SPACE : '0px' } }} />
    <Box sx={{ display: 'flex', flexDirection: 'column', minHeight: '100vh' }}>
      <Box
        component="a"
        href="#main-content"
        sx={{
          position: 'absolute',
          top: -9999,
          left: 0,
          zIndex: 9999,
          p: 1,
          bgcolor: 'primary.main',
          color: 'primary.contrastText',
          fontWeight: 700,
          borderRadius: 1,
          textDecoration: 'none',
          '&:focus': {
            top: 8,
            left: 8,
          },
        }}
      >
        Skip to main content
      </Box>

      <CriticalBanner />
      <OnboardingMount />
      <Box sx={{ display: 'flex', flex: 1, minHeight: 0 }}>
      <AppBar
        position="fixed"
        elevation={0}
        sx={{
          display: { lg: 'none' },
          top: BANNER_OFFSET,
          bgcolor: 'background.paper',
          borderBottom: '1px solid',
          borderColor: 'divider',
          color: 'text.primary',
          zIndex: (t) => t.zIndex.drawer + 1,
        }}
      >
        <Toolbar>
          <IconButton
            edge="start"
            onClick={() => setMobileOpen((prev) => !prev)}
            aria-label="Open navigation menu"
            aria-expanded={mobileOpen}
            aria-controls="mobile-nav-drawer"
            sx={{
              mr: 1,
              minWidth: 44,
              minHeight: 44,
            }}
          >
            <MenuIcon />
          </IconButton>
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexShrink: 0 }}>
            <ReeveMark size={24} />
            <Typography variant="h6" sx={{ fontWeight: 700, display: 'none', '@media (min-width:360px)': { display: 'block' } }}>
              Reeve
            </Typography>
          </Box>
          <Box sx={{ flex: 1, minWidth: 8 }} />
          <ViewModeToggle navGroups={navigationGroups} dashboardItem={dashboardItem} compact />
          {bellShown && !wideLayout ? <AlertBubble /> : null}
          <ThemeModeToggle />
        </Toolbar>
      </AppBar>

      <Backdrop
        open={mobileOpen}
        onClick={() => setMobileOpen(false)}
        sx={{ display: { lg: 'none' }, zIndex: (t) => t.zIndex.drawer - 1 }}
      />

      <Drawer
        id="mobile-nav-drawer"
        variant="permanent"
        aria-label="Navigation"
        sx={(theme) => ({
          width: { xs: 0, lg: DRAWER_WIDTH },
          flexShrink: 0,
          '& .MuiDrawer-paper': {
            width: DRAWER_WIDTH,
            boxSizing: 'border-box',
            top: BANNER_OFFSET,
            height: `calc(100% - ${BANNER_OFFSET})`,
            transform: {
              xs: mobileOpen ? 'translateX(0)' : `translateX(-${DRAWER_WIDTH}px)`,
              lg: 'none',
            },
            transition: 'transform 225ms cubic-bezier(0, 0, 0.2, 1)',
            visibility: 'visible',
            backgroundColor: SIDEBAR_BG_LIGHT,
            color: SIDEBAR_INK_LIGHT,
            borderRight: 'none',
            ...theme.applyStyles('dark', { backgroundColor: SIDEBAR_BG_DARK, color: SIDEBAR_INK_DARK }),
          },
        })}
      >
        <Box sx={{ display: 'flex', flexDirection: 'column', height: '100%' }}>
          <Toolbar sx={{ display: { lg: 'none' }, flexShrink: 0 }} />
          <Box sx={{ px: 3, pt: 3, pb: 2, display: { xs: 'none', lg: 'block' }, position: 'relative' }}>
            {bellShown && wideLayout ? (
              <Box sx={{ position: 'absolute', top: 14, right: 12, '& .MuiIconButton-root': { minWidth: 36, minHeight: 36, width: 36, height: 36 } }}>
                <AlertBubble popoverAlign="left" />
              </Box>
            ) : null}
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5, mb: 0.5 }}>
              <Box sx={{ color: 'inherit', flexShrink: 0 }}>
                <ReeveMark size={28} />
              </Box>
              <Typography
                variant="h6"
                sx={{ fontWeight: 700, lineHeight: 1.3, color: 'inherit', fontFamily: '"Spectral", serif' }}
              >
                Reeve
              </Typography>
            </Box>
            {viewMode !== 'basic' && (
              <Typography variant="caption" sx={{ color: 'inherit', opacity: 0.6, display: 'block', mt: 0.5, lineHeight: 1.4 }}>
                Rooms · Devices · Access · Integrations
              </Typography>
            )}
          </Box>
          <Box sx={{ display: { xs: 'none', lg: 'block' } }}>
            <Divider sx={{ borderColor: 'currentColor', opacity: 0.15 }} />
          </Box>

          <Box sx={{ flex: 1, overflow: 'auto', py: 1 }}>
            <nav aria-label="Primary navigation">
              <List disablePadding>
                {viewMode === 'basic' && basicNavItems.map((item) => renderNavItem(item))}

                {viewMode !== 'basic' && dashboardVisible && renderNavItem(dashboardItem)}

                {viewMode !== 'basic' &&
                  visibleGroups.map((group) =>
                    renderNavGroup(group, isGroupExpanded(group.label), () => toggleGroup(group.label), renderNavItem),
                  )}
              </List>
            </nav>
          </Box>

          <Divider sx={{ borderColor: 'currentColor', opacity: 0.15 }} />

          <Box sx={{ p: 2 }}>
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5, mb: 1.5 }}>
              <Avatar
                sx={{
                  width: 38,
                  height: 38,
                  bgcolor: SIDEBAR_BRASS,
                  color: SIDEBAR_BG_LIGHT,
                  fontSize: '0.875rem',
                  fontWeight: 700,
                }}
              >
                {getInitials(displayName)}
              </Avatar>
              <Box sx={{ overflow: 'hidden', flex: 1 }}>
                <Typography variant="body2" sx={{ fontWeight: 600, color: 'inherit' }} noWrap>
                  {displayName}
                </Typography>
                <Typography variant="caption" noWrap sx={{ display: 'block', color: 'inherit', opacity: 0.6 }}>
                  {subtitle}
                </Typography>
              </Box>
            </Box>
            {roles && (
              <Typography variant="caption" sx={{ display: 'block', mb: 1, pl: 0.25, color: 'inherit', opacity: 0.6 }}>
                {roles}
              </Typography>
            )}
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, mb: 1.5 }}>
              <ViewModeToggle navGroups={navigationGroups} dashboardItem={dashboardItem} />
              <ThemeModeToggle />
            </Box>
            <Button
              fullWidth
              variant="outlined"
              size="small"
              color="inherit"
              startIcon={<LogoutIcon fontSize="small" />}
              onClick={handleLogout}
              disabled={isLoggingOut}
              sx={{
                justifyContent: 'center',
                color: 'inherit',
                opacity: 0.7,
                borderColor: 'currentColor',
                '&:hover': { borderColor: SIDEBAR_BRASS, color: SIDEBAR_BRASS, opacity: 1 },
              }}
            >
              {isLoggingOut ? 'Signing out…' : 'Sign out'}
            </Button>
          </Box>
        </Box>
      </Drawer>

      <Box
        id="main-content"
        component="main"
        tabIndex={-1}
        sx={{
          flex: 1,
          minWidth: 0,
          bgcolor: 'background.default',
          pb: 'var(--reeve-bottom-nav-height)',
          '&:focus': { outline: 'none' },
        }}
      >
        <Toolbar sx={{ display: { lg: 'none' } }} />
        <ConnectionLine />
        {pageTitle !== null && (
          <Typography component="h1" sx={visuallyHiddenSx}>
            {pageTitle}
          </Typography>
        )}
        <PageHeaderRegistryContext.Provider value={registerPageHeader}>
          <Outlet />
        </PageHeaderRegistryContext.Provider>
      </Box>
      </Box>
      {bottomNavShown && (
        <BasicBottomNav
          items={bottomNavItems}
          isActive={(item) => isItemActive(location.pathname, item)}
          onMore={() => {
            openedByMore.current = !mobileOpen
            setMobileOpen(!mobileOpen)
          }}
          moreExpanded={mobileOpen}
          moreRef={moreRef}
        />
      )}
    </Box>

    <Snackbar
      open={automationNotification !== null}
      autoHideDuration={automationNotification?.cameraMedia ? null : 6000}
      onClose={() => setAutomationNotification(null)}
      anchorOrigin={{ vertical: 'bottom', horizontal: 'right' }}
      sx={BELOW_OVERLAYS_TOAST_SX}
    >
      {automationNotification ? automationAlert(automationNotification, () => setAutomationNotification(null)) : undefined}
    </Snackbar>
    </>
  )
}
