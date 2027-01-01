import TextFormatIcon from '@mui/icons-material/TextFormat'
import AccessTimeIcon from '@mui/icons-material/AccessTime'
import BarChartIcon from '@mui/icons-material/BarChart'
import ImageIcon from '@mui/icons-material/Image'
import LinkIcon from '@mui/icons-material/Link'
import ShowChartIcon from '@mui/icons-material/ShowChart'
import TableChartIcon from '@mui/icons-material/TableChart'
import MapIcon from '@mui/icons-material/Map'
import VideocamIcon from '@mui/icons-material/Videocam'
import UtilitiesIcon from '@mui/icons-material/ElectricBolt'
import TuneIcon from '@mui/icons-material/Tune'
import CloudIcon from '@mui/icons-material/Cloud'
import GroupIcon from '@mui/icons-material/Group'
import ToggleOnIcon from '@mui/icons-material/ToggleOn'
import Numbers from '@mui/icons-material/Numbers'
import PlusOneIcon from '@mui/icons-material/PlusOne'
import { CameraSettingsForm } from '../configuration/CameraSettingsForm'
import { ClockSettingsForm } from '../configuration/ClockSettingsForm'
import { CustomSettingsForm } from '../configuration/CustomSettingsForm'
import { DeviceSettingsForm } from '../configuration/DeviceSettingsForm'
import { HelperBooleanSettingsForm, HelperCounterSettingsForm, HelperNumberSettingsForm } from '../configuration/HelperSettingsForm'
import { HistoricalChartSettingsForm } from '../configuration/HistoricalChartSettingsForm'
import { ImageSettingsForm } from '../configuration/ImageSettingsForm'
import { LinkSettingsForm } from '../configuration/LinkSettingsForm'
import { MapSettingsForm } from '../configuration/MapSettingsForm'
import { RoomSettingsForm } from '../configuration/RoomSettingsForm'
import { SceneSettingsForm } from '../configuration/SceneSettingsForm'
import { StatCardSettingsForm } from '../configuration/StatCardSettingsForm'
import { StatisticsTableSettingsForm } from '../configuration/StatisticsTableSettingsForm'
import { TextSettingsForm } from '../configuration/TextSettingsForm'
import { UtilitySettingsForm } from '../configuration/UtilitySettingsForm'
import { WeatherSettingsForm } from '../configuration/WeatherSettingsForm'
import { describeRemovedTargets } from '../../../lib/missingReferences'
import { pluralize } from '../../../lib/plural'
import { CameraWidget } from '../widgets/CameraWidget'
import { ClockWidget } from '../widgets/ClockWidget'
import { CustomWidgetRunner } from '../widgets/custom/CustomWidgetRunner'
import { DeviceWidget } from '../widgets/DeviceWidget'
import { HelperBooleanWidget } from '../widgets/HelperBooleanWidget'
import { HelperCounterWidget } from '../widgets/HelperCounterWidget'
import { HelperNumberWidget } from '../widgets/HelperNumberWidget'
import { HistoricalChartWidget } from '../widgets/HistoricalChartWidget'
import { ImageWidget } from '../widgets/ImageWidget'
import { LinkWidget } from '../widgets/LinkWidget'
import { MapWidget } from '../widgets/MapWidget'
import { RoomSummaryWidget } from '../widgets/RoomSummaryWidget'
import { SceneWidget } from '../widgets/SceneWidget'
import { StatCardWidget } from '../widgets/StatCardWidget'
import { StatisticsTableWidget } from '../widgets/StatisticsTableWidget'
import { TextWidget } from '../widgets/TextWidget'
import { UtilityWidget } from '../widgets/UtilityWidget'
import { WeatherWidget } from '../widgets/WeatherWidget'
import type { RemovedTarget } from '../removedTargets'
import type { Widget, WidgetType } from '../types'
import type { PickerSources, WidgetDefinition } from './widgetDefinition'

const namesNothing = () => false

const refersTo = (_widget: Widget, targets: readonly RemovedTarget[]) => `Refers to ${describeRemovedTargets(targets)}`

function countParts(targets: readonly RemovedTarget[]): number {
  return new Set(targets.map((target) => target.part ?? target.targetId)).size
}

function inPart(entries: readonly { id: string; deviceId?: string }[], target: RemovedTarget): boolean {
  return entries.some((entry) => (target.part === undefined || entry.id === target.part) && entry.deviceId === target.targetId)
}

function onRemovedDevices(count: number, singular: string, plural: string): string {
  return count === 1 ? `1 ${singular} on a removed device` : `${pluralize(count, singular, plural)} on removed devices`
}

const seriesRemoval = {
  names: (widget: { series: readonly { id: string; deviceId: string }[] }, target: RemovedTarget) => inPart(widget.series, target),
  describeRemoved: (_widget: unknown, targets: readonly RemovedTarget[]) => onRemovedDevices(countParts(targets), 'series', 'series'),
}

const helperRemoval = {
  names: (widget: { helperId: string }, target: RemovedTarget) => widget.helperId === target.targetId,
  describeRemoved: () => 'Helper removed',
}

function firstHelper(sources: PickerSources, type: 'Boolean' | 'Number' | 'Counter') {
  return sources.helpers?.find((helper) => helper.type === type)
}

export const widgetDefinitions: { [T in WidgetType]: WidgetDefinition<Extract<Widget, { type: T }>> } = {
  device: {
    picker: null,
    Component: DeviceWidget,
    SettingsForm: DeviceSettingsForm,
    names: (widget, target) => widget.deviceId === target.targetId,
    describeRemoved: () => 'Device removed',
  },
  text: {
    picker: {
      name: 'Text',
      icon: TextFormatIcon,
      category: 'Status',
      create: (id) => ({ id, type: 'text', label: null, content: 'Sample text', fontSize: 'medium', fontStyle: 'normal' }),
    },
    Component: TextWidget,
    SettingsForm: TextSettingsForm,
    names: namesNothing,
    describeRemoved: refersTo,
  },
  clock: {
    picker: {
      name: 'Clock',
      icon: AccessTimeIcon,
      category: 'Status',
      create: (id) => ({ id, type: 'clock', label: null, format: 'digital', timezone: null }),
    },
    Component: ClockWidget,
    SettingsForm: ClockSettingsForm,
    names: namesNothing,
    describeRemoved: refersTo,
  },
  statCard: {
    picker: {
      name: 'Stat card',
      icon: BarChartIcon,
      category: 'Status',
      create: (id) => ({ id, type: 'statCard', label: null, title: 'Label', value: 'Value', subtitle: 'Subtitle' }),
    },
    Component: StatCardWidget,
    SettingsForm: StatCardSettingsForm,
    names: namesNothing,
    describeRemoved: refersTo,
  },
  image: {
    picker: {
      name: 'Image',
      icon: ImageIcon,
      category: 'Status',
      create: (id) => ({ id, type: 'image', label: null, url: '' }),
    },
    Component: ImageWidget,
    SettingsForm: ImageSettingsForm,
    names: namesNothing,
    describeRemoved: refersTo,
  },
  link: {
    picker: {
      name: 'Link',
      icon: LinkIcon,
      category: 'Status',
      create: (id) => ({ id, type: 'link', label: null, href: '/', external: false }),
    },
    Component: LinkWidget,
    SettingsForm: LinkSettingsForm,
    names: namesNothing,
    describeRemoved: refersTo,
  },
  historicalChart: {
    picker: {
      name: 'Historical chart',
      icon: ShowChartIcon,
      color: 'primary',
      category: 'Status',
      create: (id) => ({ id, type: 'historicalChart', label: 'Historical chart', timeRangeHours: 24, series: [] }),
    },
    Component: HistoricalChartWidget,
    SettingsForm: HistoricalChartSettingsForm,
    ...seriesRemoval,
  },
  statisticsTable: {
    picker: {
      name: 'Statistics table',
      icon: TableChartIcon,
      color: 'primary',
      category: 'Status',
      create: (id) => ({
        id,
        type: 'statisticsTable',
        label: 'Statistics',
        timeRangeHours: 24,
        series: [],
        metrics: ['min', 'max', 'avg'],
      }),
    },
    Component: StatisticsTableWidget,
    SettingsForm: StatisticsTableSettingsForm,
    ...seriesRemoval,
  },
  map: {
    picker: {
      name: 'Map',
      icon: MapIcon,
      color: 'secondary',
      category: 'Status',
      create: (id) => ({
        id,
        type: 'map',
        label: null,
        centerLat: 52.2297,
        centerLng: 21.0122,
        zoom: 13,
        showLocations: false,
        showGeofences: false,
        historyHours: 0,
        tileUrl: null,
        tileAttribution: null,
      }),
    },
    Component: MapWidget,
    SettingsForm: MapSettingsForm,
    names: namesNothing,
    describeRemoved: refersTo,
  },
  camera: {
    picker: {
      name: 'Camera',
      icon: VideocamIcon,
      color: 'secondary',
      category: 'Security',
      create: (id) => ({ id, type: 'camera', label: null, cameras: [], gridColumns: 1 }),
    },
    Component: CameraWidget,
    SettingsForm: CameraSettingsForm,
    names: (widget, target) => inPart(widget.cameras ?? [], target),
    describeRemoved: (widget, targets) =>
      (widget.cameras?.length ?? 0) <= 1 ? 'Camera device removed' : onRemovedDevices(countParts(targets), 'camera', 'cameras'),
  },
  utility: {
    picker: {
      name: 'Utilities',
      icon: UtilitiesIcon,
      color: 'warning',
      category: 'Energy',
      create: (id) => ({
        id,
        type: 'utility',
        label: 'Utilities',
        utilityTypes: ['Electricity'],
        meterIds: null,
        tariffPlanId: null,
        granularity: 'Hour',
        groupBy: 'UtilityType',
        displayMode: 'both',
        includeFixedCosts: true,
        periodMode: 'month',
        billingCycleDay: 1,
        showProjection: true,
        showComparison: true,
        multiMeter: false,
        budgetLimit: null,
      }),
    },
    Component: UtilityWidget,
    SettingsForm: UtilitySettingsForm,
    names: namesNothing,
    describeRemoved: refersTo,
  },
  scene: {
    picker: {
      name: 'Scene',
      icon: TuneIcon,
      color: 'success',
      category: 'Status',
      create: (id, sources) => ({ id, type: 'scene', label: 'Scene', sceneId: sources.scenes?.[0]?.id || '' }),
    },
    Component: SceneWidget,
    SettingsForm: SceneSettingsForm,
    names: namesNothing,
    describeRemoved: refersTo,
    visibleTo: (can) => can('scenes.control', 'scenes.manage'),
  },
  weather: {
    picker: {
      name: 'Weather',
      icon: CloudIcon,
      color: 'info',
      category: 'Climate',
      create: (id) => ({ id, type: 'weather', label: 'Weather', latitude: 52.2297, longitude: 21.0122, units: 'metric' }),
    },
    Component: WeatherWidget,
    SettingsForm: WeatherSettingsForm,
    names: namesNothing,
    describeRemoved: refersTo,
  },
  room: {
    picker: {
      name: 'Room summary',
      icon: GroupIcon,
      color: 'primary',
      category: 'Status',
      create: (id, sources) => ({ id, type: 'room', label: 'Room summary', roomId: sources.rooms?.[0]?.id || '' }),
    },
    Component: RoomSummaryWidget,
    SettingsForm: RoomSettingsForm,
    names: namesNothing,
    describeRemoved: refersTo,
  },
  helperBoolean: {
    picker: {
      name: 'Helper · Boolean',
      icon: ToggleOnIcon,
      color: 'primary',
      category: 'Helpers',
      create: (id, sources) => {
        const helper = firstHelper(sources, 'Boolean')
        return { id, type: 'helperBoolean', label: helper?.displayName ?? 'Helper Boolean', helperId: helper?.id ?? '' }
      },
    },
    Component: HelperBooleanWidget,
    SettingsForm: HelperBooleanSettingsForm,
    ...helperRemoval,
  },
  helperNumber: {
    picker: {
      name: 'Helper · Number',
      icon: Numbers,
      color: 'primary',
      category: 'Helpers',
      create: (id, sources) => {
        const helper = firstHelper(sources, 'Number')
        return { id, type: 'helperNumber', label: helper?.displayName ?? 'Helper Number', helperId: helper?.id ?? '' }
      },
    },
    Component: HelperNumberWidget,
    SettingsForm: HelperNumberSettingsForm,
    ...helperRemoval,
  },
  helperCounter: {
    picker: {
      name: 'Helper · Counter',
      icon: PlusOneIcon,
      color: 'primary',
      category: 'Helpers',
      create: (id, sources) => {
        const helper = firstHelper(sources, 'Counter')
        return { id, type: 'helperCounter', label: helper?.displayName ?? 'Helper Counter', helperId: helper?.id ?? '' }
      },
    },
    Component: HelperCounterWidget,
    SettingsForm: HelperCounterSettingsForm,
    ...helperRemoval,
  },
  custom: {
    picker: {
      name: 'Custom widget',
      icon: TuneIcon,
      color: 'secondary',
      category: 'Custom',
      create: (id) => ({ id, type: 'custom', label: 'Custom Widget', config: {}, dataBindings: {} }),
    },
    Component: CustomWidgetRunner,
    SettingsForm: CustomSettingsForm,
    names: namesNothing,
    describeRemoved: (_widget, targets) => {
      const parts = countParts(targets)
      return parts === 1 ? 'Bound device removed' : `${pluralize(parts, 'bound device')} removed`
    },
  },
}

export function definitionOf<W extends Widget>(widget: W): WidgetDefinition<W> {
  return widgetDefinitions[widget.type] as unknown as WidgetDefinition<W>
}
