import DevicesOtherOutlinedIcon from '@mui/icons-material/DevicesOtherOutlined'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Typography from '@mui/material/Typography'
import { useQuery } from '@tanstack/react-query'
import { useCallback, useEffect, useId, useMemo, useRef, useState } from 'react'
import { useLocation, useNavigate } from 'react-router-dom'

import type { Room } from '../../contracts/generated/home'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import {
  BasicDeviceDrawer,
  type BasicDrawerFocusReturn,
} from '../devices/basic/BasicDeviceDrawer'
import { RoomSection } from './RoomSection'
import { isShownOnStart } from './basicDeviceVisibility'
import { basicTypedDevicesQueryOptions } from '../devices/typedDevicesQuery'
import { useBasicUnavailableSet } from '../devices/basic/basicAvailability'
import { HomeSummaryStrip } from './HomeSummaryStrip'
import { summariseHome } from './homeSummary'
import { useMainMeters } from '../energy/useMainMeters'
import { QuickScenes } from './QuickScenes'
import { formatStartDate, greetingForHour, hourInZone } from './startGreeting'
import { useHomeTimeZone } from './useHomeTimeZone'

const FAVOURITES_TITLE = 'Favourites'
const UNASSIGNED_TITLE = 'Other'
const EMPTY_TITLE = 'No devices yet'
const EMPTY_LABEL = 'You do not have any devices yet.'
const ERROR_LABEL = 'Devices could not be loaded.'
const LOADING_LABEL = 'Loading devices'
const FAVOURITES_ERROR_LABEL = 'Favourites could not be loaded.'
const RETRY_LABEL = 'Try again'

const INITIAL_TILE_BUDGET = 60

export function HomeView() {
  const devicesQuery = useQuery(basicTypedDevicesQueryOptions)
  const preferencesQuery = useQuery({
    queryKey: queryKeys.userPreferences.me,
    queryFn: ({ signal }) => apiClient.users.getMyPreferences(signal),
  })
  const roomsQuery = useQuery({
    queryKey: queryKeys.rooms,
    queryFn: ({ signal }) => apiClient.rooms.list(signal),
    retry: false,
  })

  const navigate = useNavigate()
  const locationState = useLocation().state
  const selectedDeviceId = readDrawerDeviceId(locationState)

  const location = useLocation()
  const latestStateRef = useRef(locationState)
  const latestUrlRef = useRef('')
  useEffect(() => {
    latestStateRef.current = locationState
  }, [locationState])
  useEffect(() => {
    latestUrlRef.current = `${location.pathname}${location.search}${location.hash}`
  }, [location.pathname, location.search, location.hash])

  const viewableDevices = useMemo(
    () => (devicesQuery.data ?? []).filter((device) => device.effectiveAccess.canView),
    [devicesQuery.data],
  )
  const devices = useMemo(() => viewableDevices.filter(isShownOnStart), [viewableDevices])

  const unavailableIds = useBasicUnavailableSet(viewableDevices)
  const { draw } = useMainMeters(viewableDevices, unavailableIds)
  const summary = useMemo(
    () => summariseHome(viewableDevices, unavailableIds, draw),
    [viewableDevices, unavailableIds, draw],
  )

  const favouriteDeviceIds = preferencesQuery.data?.favoriteDeviceIds

  const favouritesSection = useMemo(
    () => buildFavouritesSection(devices, favouriteDeviceIds),
    [devices, favouriteDeviceIds],
  )

  const roomSections = useMemo(
    () => buildRoomSections(devices, roomsQuery.data),
    [devices, roomsQuery.data],
  )

  const sections = useMemo(
    () =>
      allocateTileBudget(
        favouritesSection === null ? roomSections : [favouritesSection, ...roomSections],
      ),
    [favouritesSection, roomSections],
  )

  const selectedDevice = useMemo(
    () => devices.find((device) => device.id === selectedDeviceId) ?? null,
    [devices, selectedDeviceId],
  )

  const sectionHeadingIdPrefix = useId()
  const [originSectionHeadingId, setOriginSectionHeadingId] = useState<string | null>(null)
  const focusReturn = useMemo<BasicDrawerFocusReturn>(() => {
    if (selectedDeviceId === null) {
      return { twinSectionHeadingId: null, originSectionHeadingId: null }
    }
    const twin = sections.find(
      (section) =>
        `${sectionHeadingIdPrefix}${section.key}` !== originSectionHeadingId &&
        section.devices.some((device) => device.id === selectedDeviceId),
    )
    return {
      twinSectionHeadingId: twin === undefined ? null : `${sectionHeadingIdPrefix}${twin.key}`,
      originSectionHeadingId,
    }
  }, [sections, selectedDeviceId, originSectionHeadingId, sectionHeadingIdPrefix])

  const staleSelection = devicesQuery.isSuccess && selectedDeviceId !== null && selectedDevice === null
  useEffect(() => {
    if (!staleSelection) return
    void navigate(`${location.pathname}${location.search}${location.hash}`, {
      replace: true,
      state: withoutDrawerDeviceId(locationState),
    })
  }, [staleSelection, navigate, locationState, location.pathname, location.search, location.hash])

  const handleOpenDevice = useCallback(
    (device: TypedDeviceSummary, sectionHeadingId: string) => {
      setOriginSectionHeadingId(sectionHeadingId)
      const ownedToken = readDrawerToken(latestStateRef.current)
      const reusing = ownedToken !== null && ownedToken === pushedTokenRef.current
      const token = reusing ? ownedToken : mintDrawerToken()
      pushedTokenRef.current = token
      void navigate(latestUrlRef.current, {
        replace: reusing,
        state: {
          ...asStateObject(latestStateRef.current),
          [DRAWER_STATE_KEY]: device.id,
          [DRAWER_TOKEN_KEY]: token,
        },
      })
    },
    [navigate],
  )
  const popPendingRef = useRef(false)
  const pushedTokenRef = useRef<string | null>(null)
  const [shieldActive, setShieldActive] = useState(false)
  useEffect(() => {
    if (selectedDeviceId === null) popPendingRef.current = false
  }, [selectedDeviceId])
  const handleCloseDrawer = useCallback(() => {
    if (selectedDeviceId === null) return
    if (popPendingRef.current) return
    popPendingRef.current = true
    setShieldActive(true)
    void navigate(`${location.pathname}${location.search}${location.hash}`, {
      replace: true,
      state: withoutDrawerDeviceId(locationState),
    })
  }, [navigate, selectedDeviceId, locationState, location.pathname, location.search, location.hash])

  const lastPointerRef = useRef<{ x: number; y: number } | null>(null)
  useEffect(() => {
    const onDown = (event: PointerEvent) => {
      lastPointerRef.current = { x: event.clientX, y: event.clientY }
    }
    window.addEventListener('pointerdown', onDown, { passive: true, capture: true })
    return () => window.removeEventListener('pointerdown', onDown, { capture: true })
  }, [])

  useEffect(() => {
    if (!shieldActive) return
    const armedAt = Date.now()
    const origin = lastPointerRef.current
    const onMove = (event: PointerEvent) => {
      if (Date.now() - armedAt < DISMISS_SHIELD_MIN_MS) return
      if (origin === null) { setShieldActive(false); return }
      const dx = event.clientX - origin.x
      const dy = event.clientY - origin.y
      if (Math.hypot(dx, dy) > DISMISS_SHIELD_RELEASE_PX) setShieldActive(false)
    }
    window.addEventListener('pointermove', onMove, { passive: true })
    const timer = setTimeout(() => setShieldActive(false), DISMISS_SHIELD_MAX_MS)
    return () => {
      window.removeEventListener('pointermove', onMove)
      clearTimeout(timer)
    }
  }, [shieldActive])

  return (
    <Box sx={(theme) => ({ p: theme.reeve.space.page, maxWidth: theme.reeve.width.start, mx: 'auto' })}>
      <Box
        sx={{
          display: 'flex',
          flexWrap: 'wrap',
          alignItems: 'flex-end',
          justifyContent: 'space-between',
          gap: 2,
          mb: 3,
        }}
      >
        <StartHeading />
        <QuickScenes />
      </Box>

      {devicesQuery.isSuccess && <HomeSummaryStrip summary={summary} />}

      {devicesQuery.isPending && (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 6 }}>
          <CircularProgress aria-label={LOADING_LABEL} />
        </Box>
      )}

      {devicesQuery.isError && <Alert severity="error">{ERROR_LABEL}</Alert>}

      {preferencesQuery.isError && (
        <Alert
          severity="warning"
          sx={{ mb: 2 }}
          action={
            <Button
              color="inherit"
              size="small"
              disabled={preferencesQuery.isFetching}
              onClick={() => void preferencesQuery.refetch()}
            >
              {RETRY_LABEL}
            </Button>
          }
        >
          {FAVOURITES_ERROR_LABEL}
        </Alert>
      )}

      {!devicesQuery.isPending && !devicesQuery.isError && sections.length === 0 && (
        <Box
          data-testid="basic-start-empty"
          sx={{
            display: 'flex',
            flexDirection: 'column',
            alignItems: 'center',
            textAlign: 'center',
            gap: 1,
            py: 6,
          }}
        >
          <DevicesOtherOutlinedIcon
            aria-hidden
            sx={{ fontSize: 48, color: 'text.disabled' }}
          />
          <Typography component="h2" variant="h6" sx={{ fontWeight: 700 }}>
            {EMPTY_TITLE}
          </Typography>
          <Typography color="textSecondary">{EMPTY_LABEL}</Typography>
        </Box>
      )}

      {sections.map((section) => (
        <RoomSection
          key={section.key}
          title={section.title}
          headingId={`${sectionHeadingIdPrefix}${section.key}`}
          devices={section.devices}
          initialVisibleCount={section.initialVisibleCount}
          onOpenDevice={handleOpenDevice}
        />
      ))}

      <BasicDeviceDrawer
        device={selectedDevice}
        focusReturn={focusReturn}
        onClose={handleCloseDrawer}
      />

      {shieldActive && (
        <Box
          aria-hidden
          data-testid="basic-drawer-dismiss-shield"
          sx={(theme) => ({
            position: 'fixed',
            inset: 0,
            zIndex: theme.zIndex.drawer + 2,
          })}
        />
      )}
    </Box>
  )
}

const HEADING_TICK_MS = 60 * 1000

function StartHeading() {
  const home = useHomeTimeZone()
  const [now, setNow] = useState(() => new Date())
  useEffect(() => {
    const timer = setInterval(() => setNow(new Date()), HEADING_TICK_MS)
    return () => clearInterval(timer)
  }, [])

  const timeZone = home.timeZone

  return (
    <Box sx={{ visibility: home.isPending ? 'hidden' : 'visible' }}>
      <Typography variant="body2" color="textSecondary">
        {formatStartDate(now, timeZone)}
      </Typography>
      <Typography
        variant="h4"
        component="h1"
        sx={{ fontSize: { xs: '1.625rem', sm: '2rem' }, lineHeight: 1.2, fontWeight: 700, letterSpacing: '-0.02em' }}
      >
        {greetingForHour(hourInZone(now, timeZone))}
      </Typography>
    </Box>
  )
}

const DRAWER_STATE_KEY = 'basicDrawerDeviceId'

function asStateObject(state: unknown): Record<string, unknown> {
  return typeof state === 'object' && state !== null ? (state as Record<string, unknown>) : {}
}

function readDrawerDeviceId(state: unknown): string | null {
  const value = asStateObject(state)[DRAWER_STATE_KEY]
  return typeof value === 'string' && value.length > 0 ? value : null
}

function withoutDrawerDeviceId(state: unknown): Record<string, unknown> {
  const rest = { ...asStateObject(state) }
  delete rest[DRAWER_STATE_KEY]
  return rest
}

const DRAWER_TOKEN_KEY = 'basicDrawerToken'

function readDrawerToken(state: unknown): string | null {
  const value = asStateObject(state)[DRAWER_TOKEN_KEY]
  return typeof value === 'string' && value.length > 0 ? value : null
}

let drawerTokenCounter = 0
function mintDrawerToken(): string {
  const uuid = globalThis.crypto?.randomUUID?.()
  if (uuid) return uuid
  drawerTokenCounter += 1
  return `drawer-${drawerTokenCounter}`
}

const DISMISS_SHIELD_MIN_MS = 300
const DISMISS_SHIELD_MAX_MS = 1500
const DISMISS_SHIELD_RELEASE_PX = 24

interface StartSection {
  key: string
  title: string
  devices: TypedDeviceSummary[]
}

interface BudgetedSection extends StartSection {
  initialVisibleCount: number
}

function allocateTileBudget(sections: StartSection[]): BudgetedSection[] {
  let remaining = INITIAL_TILE_BUDGET

  return sections.map((section) => {
    const initialVisibleCount = Math.min(section.devices.length, remaining)
    remaining -= initialVisibleCount
    return { ...section, initialVisibleCount }
  })
}

function buildFavouritesSection(
  devices: TypedDeviceSummary[],
  favouriteDeviceIds: string[] | undefined,
): StartSection | null {
  if (favouriteDeviceIds === undefined || favouriteDeviceIds.length === 0) return null

  const deviceById = new Map(devices.map((device) => [device.id, device]))

  const favourites = favouriteDeviceIds
    .map((id) => deviceById.get(id))
    .filter((device): device is TypedDeviceSummary => device !== undefined)

  if (favourites.length === 0) return null
  return { key: 'favourites', title: FAVOURITES_TITLE, devices: favourites }
}

function buildRoomSections(
  devices: TypedDeviceSummary[],
  roomList: Room[] | undefined,
): StartSection[] {
  const sections: StartSection[] = []
  const rooms = roomList ?? []

  const roomNameById = new Map(rooms.map((room) => [room.id, room.name]))

  const byRoomId = new Map<string, StartSection>()
  const unassigned: TypedDeviceSummary[] = []

  for (const device of devices) {
    const roomId = device.roomId
    const title = roomId === null ? null : (roomNameById.get(roomId) ?? device.roomName)
    if (roomId === null || title === null || title === undefined || title.trim() === '') {
      unassigned.push(device)
      continue
    }

    const existing = byRoomId.get(roomId)
    if (existing === undefined) {
      byRoomId.set(roomId, { key: `room:${roomId}`, title, devices: [device] })
    } else {
      existing.devices.push(device)
    }
  }

  const orderedRoomIds = [
    ...rooms.map((room) => room.id).filter((roomId) => byRoomId.has(roomId)),
    ...[...byRoomId.keys()].filter((roomId) => !roomNameById.has(roomId)),
  ]

  for (const roomId of orderedRoomIds) {
    const section = byRoomId.get(roomId)
    if (section !== undefined) sections.push(section)
  }

  if (unassigned.length > 0) {
    sections.push({ key: 'unassigned', title: UNASSIGNED_TITLE, devices: unassigned })
  }

  return sections
}
