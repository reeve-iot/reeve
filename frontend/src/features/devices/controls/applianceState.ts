import type { ComponentType } from 'react'
import type { SvgIconProps } from '@mui/material/SvgIcon'
import KitchenOutlinedIcon from '@mui/icons-material/KitchenOutlined'
import LocalLaundryServiceOutlinedIcon from '@mui/icons-material/LocalLaundryServiceOutlined'
import MicrowaveOutlinedIcon from '@mui/icons-material/MicrowaveOutlined'
import CountertopsOutlinedIcon from '@mui/icons-material/CountertopsOutlined'

export const ApplianceCapabilityKeys = {
  deviceClass: 'appliance.deviceClass',
  operationalState: 'appliance.operationalState',
  command: 'appliance.command',
  mode: 'appliance.mode',
  phase: 'appliance.phase',
  remainingTime: 'appliance.remainingTime',
  error: 'appliance.error',
  isOn: 'appliance.isOn',
  channels: 'appliance.channels',
} as const

export const APPLIANCE_COMMANDS = ['start', 'pause', 'resume', 'stop'] as const

export type ApplianceCommand = (typeof APPLIANCE_COMMANDS)[number]

const COMMANDS_BY_STATE: Readonly<Record<string, readonly ApplianceCommand[]>> = {
  stopped: ['start'],
  running: ['pause', 'stop'],
  paused: ['resume', 'stop'],
  error: ['stop'],
}

export function applianceCommandAccepted(command: ApplianceCommand, operationalState: string | null): boolean {
  if (operationalState === null) return true
  const accepted = COMMANDS_BY_STATE[operationalState]
  return accepted === undefined || accepted.includes(command)
}

export function formatRemainingTime(seconds: number): string {
  if (!Number.isFinite(seconds) || seconds < 0) return ''
  if (seconds < 60) return `${Math.round(seconds)}\u00a0s`
  const totalMinutes = Math.ceil(seconds / 60)
  const hours = Math.floor(totalMinutes / 60)
  const minutes = totalMinutes % 60
  if (hours === 0) return `${minutes}\u00a0min`
  return minutes === 0 ? `${hours}\u00a0h` : `${hours}\u00a0h ${minutes}\u00a0min`
}

const CLASS_ICONS: Readonly<Record<string, ComponentType<SvgIconProps>>> = {
  microwave_oven: MicrowaveOutlinedIcon,
  oven: KitchenOutlinedIcon,
  cooktop: CountertopsOutlinedIcon,
  dishwasher: CountertopsOutlinedIcon,
  laundry_washer: LocalLaundryServiceOutlinedIcon,
  laundry_dryer: LocalLaundryServiceOutlinedIcon,
  refrigerator: KitchenOutlinedIcon,
}

export function applianceClassIcon(deviceClass: string | null): ComponentType<SvgIconProps> {
  return (deviceClass !== null ? CLASS_ICONS[deviceClass] : undefined) ?? KitchenOutlinedIcon
}

const CHANNEL_GROUP_TITLES: Readonly<Record<string, string>> = {
  refrigerator: 'Compartments',
  cooktop: 'Cook surfaces',
}

export function applianceChannelGroupTitle(deviceClass: string | null): string {
  return (deviceClass !== null ? CHANNEL_GROUP_TITLES[deviceClass] : undefined) ?? 'Channels'
}
