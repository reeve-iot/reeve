import type { ReactElement } from 'react'
import BathtubIcon from '@mui/icons-material/Bathtub'
import BedIcon from '@mui/icons-material/Bed'
import BuildIcon from '@mui/icons-material/Build'
import ChairIcon from '@mui/icons-material/Chair'
import DinnerDiningIcon from '@mui/icons-material/DinnerDining'
import FitnessCenterIcon from '@mui/icons-material/FitnessCenter'
import GarageIcon from '@mui/icons-material/Garage'
import HomeIcon from '@mui/icons-material/Home'
import KitchenIcon from '@mui/icons-material/Kitchen'
import LocalLaundryServiceIcon from '@mui/icons-material/LocalLaundryService'
import MeetingRoomIcon from '@mui/icons-material/MeetingRoom'
import MenuBookIcon from '@mui/icons-material/MenuBook'
import MusicNoteIcon from '@mui/icons-material/MusicNote'
import PoolIcon from '@mui/icons-material/Pool'
import SportsEsportsIcon from '@mui/icons-material/SportsEsports'
import WbSunnyIcon from '@mui/icons-material/WbSunny'
import WeekendIcon from '@mui/icons-material/Weekend'
import WorkIcon from '@mui/icons-material/Work'
import YardIcon from '@mui/icons-material/Yard'

export interface RoomIconOption {
  key: string
  label: string
  icon: ReactElement
}

const DEFAULT_ROOM_ICON = <MeetingRoomIcon />

export const ROOM_ICON_OPTIONS: readonly RoomIconOption[] = [
  { key: 'home', label: 'Home', icon: <HomeIcon /> },
  { key: 'living-room', label: 'Living room', icon: <WeekendIcon /> },
  { key: 'bedroom', label: 'Bedroom', icon: <BedIcon /> },
  { key: 'kitchen', label: 'Kitchen', icon: <KitchenIcon /> },
  { key: 'dining-room', label: 'Dining room', icon: <DinnerDiningIcon /> },
  { key: 'bathroom', label: 'Bathroom', icon: <BathtubIcon /> },
  { key: 'office', label: 'Office', icon: <WorkIcon /> },
  { key: 'study', label: 'Study', icon: <MenuBookIcon /> },
  { key: 'lounge', label: 'Lounge', icon: <ChairIcon /> },
  { key: 'hallway', label: 'Hallway', icon: <MeetingRoomIcon /> },
  { key: 'sunroom', label: 'Sunroom', icon: <WbSunnyIcon /> },
  { key: 'garden', label: 'Garden', icon: <YardIcon /> },
  { key: 'garage', label: 'Garage', icon: <GarageIcon /> },
  { key: 'laundry', label: 'Laundry', icon: <LocalLaundryServiceIcon /> },
  { key: 'game-room', label: 'Game room', icon: <SportsEsportsIcon /> },
  { key: 'music-room', label: 'Music room', icon: <MusicNoteIcon /> },
  { key: 'gym', label: 'Gym', icon: <FitnessCenterIcon /> },
  { key: 'pool', label: 'Pool', icon: <PoolIcon /> },
  { key: 'workshop', label: 'Workshop', icon: <BuildIcon /> },
]

const ICONS_BY_KEY = new Map(ROOM_ICON_OPTIONS.map((option) => [option.key, option]))

export function findRoomIconOption(value: string | null | undefined): RoomIconOption | undefined {
  if (!value) return undefined
  return ICONS_BY_KEY.get(value)
}

export function roomIconElement(value: string | null | undefined): ReactElement {
  return findRoomIconOption(value)?.icon ?? DEFAULT_ROOM_ICON
}
