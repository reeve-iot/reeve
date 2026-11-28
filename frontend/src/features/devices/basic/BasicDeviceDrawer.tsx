import CloseIcon from '@mui/icons-material/Close'
import { Box, Divider, Drawer, IconButton, Stack, Typography } from '@mui/material'
import type { Theme } from '@mui/material/styles'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { FavouriteStar } from '../../../components/FavouriteStar'
import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { DrawerPresentationContext } from '../controls/drawerPresentation'
import { useHistoryFollowsDeviceState } from '../useHistoryFollowsDeviceState'
import { useBasicUnavailable } from './basicAvailability'
import { BasicDeviceActivityCard } from './BasicDeviceActivityCard'
import { BasicDeviceControlCard } from './BasicDeviceControlCard'
import { BasicDeviceHistoryCard } from './BasicDeviceHistoryCard'

export interface BasicDrawerFocusReturn {
  twinSectionHeadingId: string | null
  originSectionHeadingId: string | null
}

const NO_FOCUS_RETURN: BasicDrawerFocusReturn = {
  twinSectionHeadingId: null,
  originSectionHeadingId: null,
}

export interface BasicDeviceDrawerProps {
  device: TypedDeviceSummary | null
  open?: boolean
  focusReturn?: BasicDrawerFocusReturn | null
  onClose: () => void
}

const MAIN_SCOPE_SELECTORS = ['main', '[role="main"]'] as const

const TILE_CANDIDATE_SELECTOR = 'button[aria-label], a[aria-label], [role="button"][aria-label]'

const LABELLED_SECTION_SELECTOR = 'section[aria-labelledby], [role="region"][aria-labelledby]'

function sectionByHeadingId(headingId: string | null): HTMLElement | null {
  if (headingId === null) return null
  for (const scope of MAIN_SCOPE_SELECTORS) {
    for (const root of document.querySelectorAll<HTMLElement>(scope)) {
      for (const section of root.querySelectorAll<HTMLElement>(LABELLED_SECTION_SELECTOR)) {
        if (section.getAttribute('aria-labelledby') === headingId) return section
      }
    }
  }
  return null
}

function headingById(headingId: string | null): HTMLElement | null {
  if (headingId === null) return null
  return document.getElementById(headingId)
}

function findSurvivingTwinTile(
  friendlyName: string,
  twinSectionHeadingId: string | null,
): HTMLElement | null {
  if (friendlyName === '') return null
  const section = sectionByHeadingId(twinSectionHeadingId)
  if (section === null) return null
  for (const candidate of section.querySelectorAll<HTMLElement>(TILE_CANDIDATE_SELECTOR)) {
    if (candidate.getAttribute('aria-label') === friendlyName && candidate.isConnected) return candidate
  }
  return null
}

function sectionHeadingFor(tile: HTMLElement): HTMLElement | null {
  const section = tile.closest<HTMLElement>('section[aria-labelledby]')
  return headingById(section?.getAttribute('aria-labelledby') ?? null)
}

function focusStaticAnchor(target: HTMLElement) {
  if (!target.hasAttribute('tabindex')) target.setAttribute('tabindex', '-1')
  target.focus()
}

function DrawerSettingsSlot({ device, onTarget }: { device: TypedDeviceSummary; onTarget: (element: HTMLElement | null) => void }) {
  const unavailable = useBasicUnavailable(device)
  return <Box ref={onTarget} data-testid="basic-drawer-settings-slot" sx={{ '&:empty': { display: 'none' }, opacity: unavailable ? 0.5 : 1 }} />
}

export function BasicDeviceDrawer({ device, open, focusReturn, onClose }: BasicDeviceDrawerProps) {
  const isOpen = (open ?? device !== null) && device !== null
  useHistoryFollowsDeviceState(isOpen ? device?.id : null, isOpen ? device?.canonicalState : null)

  const lastOpenDeviceNameRef = useRef<string | null>(null)
  const lastOpenFocusReturnRef = useRef<BasicDrawerFocusReturn>(NO_FOCUS_RETURN)
  useEffect(() => {
    if (!isOpen || device === null) return
    lastOpenDeviceNameRef.current = device.friendlyName
    lastOpenFocusReturnRef.current = focusReturn ?? NO_FOCUS_RETURN
  }, [isOpen, device, focusReturn])

  const repairFocusAfterExit = useCallback(() => {
    window.setTimeout(() => {
      if (document.activeElement !== null && document.activeElement !== document.body) return

      const deviceName = lastOpenDeviceNameRef.current
      const { twinSectionHeadingId, originSectionHeadingId } = lastOpenFocusReturnRef.current
      const twin =
        deviceName === null ? null : findSurvivingTwinTile(deviceName, twinSectionHeadingId)
      if (twin !== null) {
        twin.focus()
        if (document.activeElement === twin) return
      }

      for (const heading of [
        twin === null ? null : sectionHeadingFor(twin),
        headingById(twinSectionHeadingId),
        headingById(originSectionHeadingId),
      ]) {
        if (heading === null) continue
        focusStaticAnchor(heading)
        return
      }

      for (const selector of MAIN_SCOPE_SELECTORS) {
        const fallback = document.querySelector<HTMLElement>(selector)
        if (fallback === null) continue
        focusStaticAnchor(fallback)
        return
      }
    }, 0)
  }, [])

  const handleClose = useCallback(() => {
    onClose()
  }, [onClose])

  const [settingsTarget, setSettingsTarget] = useState<HTMLElement | null>(null)
  const presentation = useMemo(() => ({ settingsTarget }), [settingsTarget])

  return (
    <Drawer
      anchor="right"
      open={isOpen}
      onClose={handleClose}
      sx={{ zIndex: (theme) => theme.zIndex.drawer + 2 }}
      slotProps={{
        transition: { onExited: repairFocusAfterExit },
        paper: {
          role: 'dialog',
          'aria-modal': true,
          'aria-label': device?.friendlyName,
          sx: (theme: Theme) => ({ width: { xs: '100%', sm: theme.reeve.width.drawer }, maxWidth: '100%' }),
        },
      }}
    >
      {device !== null && (
        <>
          <Box
            sx={{
              p: 2,
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'space-between',
              gap: 1,
            }}
          >
            <Box sx={{ minWidth: 0, flex: 1 }}>
              <Typography variant="h6" component="h2" sx={{ wordBreak: 'break-word' }}>
                {device.friendlyName}
              </Typography>
              {device.roomName && (
                <Typography variant="body2" color="textSecondary" data-testid="basic-drawer-room">
                  {device.roomName}
                </Typography>
              )}
            </Box>
            <FavouriteStar deviceId={device.id} deviceName={device.friendlyName} />
            <IconButton onClick={handleClose} aria-label="Close" edge="end">
              <CloseIcon />
            </IconButton>
          </Box>
          <Divider />
          <DrawerPresentationContext.Provider value={presentation}>
            <Stack spacing={2} sx={{ p: 2 }} data-testid="basic-drawer-cards">
              <BasicDeviceControlCard device={device} />
              <BasicDeviceHistoryCard device={device} />
              <BasicDeviceActivityCard device={device} />
              <DrawerSettingsSlot device={device} onTarget={setSettingsTarget} />
            </Stack>
          </DrawerPresentationContext.Provider>
        </>
      )}
    </Drawer>
  )
}
