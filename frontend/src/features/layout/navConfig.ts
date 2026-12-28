import { createElement } from 'react'

import ChildFriendlyOutlinedIcon from '@mui/icons-material/ChildFriendlyOutlined'
import DashboardOutlinedIcon from '@mui/icons-material/DashboardOutlined'
import DeviceHubOutlinedIcon from '@mui/icons-material/DeviceHubOutlined'
import ExtensionOutlinedIcon from '@mui/icons-material/ExtensionOutlined'
import HistoryOutlinedIcon from '@mui/icons-material/HistoryOutlined'
import HouseOutlinedIcon from '@mui/icons-material/HouseOutlined'
import HubOutlinedIcon from '@mui/icons-material/HubOutlined'
import MonitorHeartOutlinedIcon from '@mui/icons-material/MonitorHeartOutlined'
import LocationOnOutlinedIcon from '@mui/icons-material/LocationOnOutlined'
import MovieOutlinedIcon from '@mui/icons-material/MovieOutlined'
import PeopleOutlinedIcon from '@mui/icons-material/PeopleOutlined'
import PublicOutlinedIcon from '@mui/icons-material/PublicOutlined'
import SecurityOutlinedIcon from '@mui/icons-material/SecurityOutlined'
import SmartToyOutlinedIcon from '@mui/icons-material/SmartToyOutlined'
import StorageOutlinedIcon from '@mui/icons-material/StorageOutlined'
import UtilityIcon from '@mui/icons-material/ElectricBoltOutlined'
import VideocamOutlinedIcon from '@mui/icons-material/VideocamOutlined'
import VpnKeyOutlinedIcon from '@mui/icons-material/VpnKeyOutlined'
import WidgetsOutlinedIcon from '@mui/icons-material/WidgetsOutlined'

import { INTEGRATION_VIEW_PERMISSIONS } from '../auth/authStore'
import { SYSTEM_VIEW_PERMISSIONS } from '../system/systemTabs'
import type { NavigationGroup, NavigationItem } from './pluginNav'

export const dashboardItem: NavigationItem = {
  to: '/app/dashboard',
  label: 'Dashboard',
  requiredPermissions: ['rooms.view', 'devices.view'],
  icon: createElement(DashboardOutlinedIcon, { fontSize: 'small' }),
}

export const navigationGroups: NavigationGroup[] = [
  {
    label: 'Home control',
    items: [
      {
        to: '/app',
        label: 'Start',
        icon: createElement(HouseOutlinedIcon, { fontSize: 'small' }),
        basicOnly: true,
        exact: true,
      },
      {
        to: '/app/devices',
        label: 'Physical devices',
        requiredPermissions: ['devices.view', 'devices.control'],
        icon: createElement(DeviceHubOutlinedIcon, { fontSize: 'small' }),
        basicHidden: true,
      },
      {
        to: '/app/logical-devices',
        label: 'Logical devices',
        requiredPermissions: ['devices.view', 'devices.manage'],
        icon: createElement(DeviceHubOutlinedIcon, { fontSize: 'small' }),
        matchPaths: ['/app/logical-devices', '/app/discovered-devices', '/app/merge-suggestions'],
        basicHidden: true,
      },
      {
        to: '/app/scenes',
        label: 'Scenes',
        requiredPermissions: ['scenes.control', 'scenes.manage'],
        icon: createElement(MovieOutlinedIcon, { fontSize: 'small' }),
      },
      {
        to: '/app/admin/household',
        label: 'Household',
        requiredPermissions: ['rooms.manage', 'devices.manage'],
        icon: createElement(HouseOutlinedIcon, { fontSize: 'small' }),
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/automations',
        label: 'Automations',
        requiredPermissions: ['automations.manage', 'helpers.manage'],
        icon: createElement(SmartToyOutlinedIcon, { fontSize: 'small' }),
        matchPaths: ['/app/automations', '/app/settings/helpers'],
      },
      {
        to: '/app/geofences',
        label: 'Geofences',
        requiredPermissions: ['geofences.view'],
        icon: createElement(LocationOnOutlinedIcon, { fontSize: 'small' }),
        basicHidden: true,
      },
      {
        to: '/app/baby-monitor',
        label: 'Baby monitor',
        requiredPermissions: ['babymonitor.manage'],
        requiredFeature: 'babyMonitor',
        icon: createElement(ChildFriendlyOutlinedIcon, { fontSize: 'small' }),
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/geofences',
        label: 'Map',
        icon: createElement(LocationOnOutlinedIcon, { fontSize: 'small' }),
        basicOnly: true,
      },
      {
        to: '/app/workflows',
        label: 'Workflows',
        requiredPermissions: ['automations.manage'],
        icon: createElement(HubOutlinedIcon, { fontSize: 'small' }),
        matchPaths: [
          '/app/workflows',
          '/app/admin/workflows/executions',
          '/app/automations/webhooks',
        ],
        basicHidden: true,
        advancedOnly: true,
      },
    ],
  },
  {
    label: 'Energy',
    items: [
      {
        to: '/app/energy',
        label: 'Energy',
        requiredPermissions: ['devices.view'],
        icon: createElement(UtilityIcon, { fontSize: 'small' }),
        basicOnly: true,
      },
      {
        to: '/app/utility/meters',
        label: 'Utility meters',
        requiredPermissions: ['utility.view'],
        icon: createElement(UtilityIcon, { fontSize: 'small' }),
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/utility/tariffs',
        label: 'Tariff plans',
        requiredPermissions: ['utility.view'],
        icon: createElement(UtilityIcon, { fontSize: 'small' }),
        basicHidden: true,
        advancedOnly: true,
      },
    ],
  },
  {
    label: 'Extensions',
    items: [
      {
        to: '/app/blueprints',
        label: 'Blueprints',
        requiredPermissions: ['blueprints.install'],
        icon: createElement(ExtensionOutlinedIcon, { fontSize: 'small' }),
        matchPaths: [
          '/app/blueprints',
          '/app/admin/blueprints/repositories',
        ],
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/widgets',
        label: 'Widgets',
        requiredPermissions: ['widgets.install'],
        icon: createElement(WidgetsOutlinedIcon, { fontSize: 'small' }),
        matchPaths: [
          '/app/widgets',
          '/app/admin/widgets/repositories',
        ],
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/admin/plugins',
        label: 'Plugins',
        requiredPermissions: INTEGRATION_VIEW_PERMISSIONS,
        icon: createElement(ExtensionOutlinedIcon, { fontSize: 'small' }),
        matchPaths: [
          '/app/admin/plugins',
          '/app/admin/plugin-marketplace',
          '/app/admin/plugin-repositories',
          '/app/admin/plugin-trusted-keys',
          '/app/admin/plugin-pools',
        ],
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/admin/resource-indexes',
        label: 'Publisher indexes',
        requiredPermissions: INTEGRATION_VIEW_PERMISSIONS,
        icon: createElement(HubOutlinedIcon, { fontSize: 'small' }),
        matchPaths: ['/app/admin/resource-indexes'],
        basicHidden: true,
        advancedOnly: true,
      },
    ],
  },
  {
    label: 'Integrations',
    items: [
      {
        to: '/app/admin/matter-bridge',
        label: 'Matter bridge',
        requiredPermissions: INTEGRATION_VIEW_PERMISSIONS,
        icon: createElement(HubOutlinedIcon, { fontSize: 'small' }),
        matchPaths: ['/app/admin/matter-bridge'],
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/admin/media-plane',
        label: 'Media plane',
        requiredPermissions: ['cameras.media.view'],
        icon: createElement(VideocamOutlinedIcon, { fontSize: 'small' }),
        matchPaths: ['/app/admin/media-plane'],
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/admin/integrations/oidc',
        label: 'OIDC',
        requiredPermissions: ['integrations.manage'],
        icon: createElement(VpnKeyOutlinedIcon, { fontSize: 'small' }),
        matchPaths: ['/app/admin/integrations/oidc'],
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/admin/integrations/secrets',
        label: 'Secrets',
        requiredPermissions: ['secrets.bind'],
        icon: createElement(VpnKeyOutlinedIcon, { fontSize: 'small' }),
        matchPaths: ['/app/admin/integrations/secrets'],
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/admin/integrations/workload-orchestrator',
        label: 'Workloads',
        requiredPermissions: INTEGRATION_VIEW_PERMISSIONS,
        icon: createElement(StorageOutlinedIcon, { fontSize: 'small' }),
        matchPaths: ['/app/admin/integrations/workload-orchestrator'],
        basicHidden: true,
        advancedOnly: true,
      },
    ],
  },
  {
    label: 'Access',
    items: [
      {
        to: '/app/admin/users',
        label: 'Users & roles',
        requiredPermissions: ['users.manage', 'roles.manage'],
        icon: createElement(PeopleOutlinedIcon, { fontSize: 'small' }),
        matchPaths: ['/app/admin/users', '/app/admin/roles'],
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/settings/tokens',
        label: 'API tokens',
        icon: createElement(VpnKeyOutlinedIcon, { fontSize: 'small' }),
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/settings/security',
        label: 'Security',
        icon: createElement(SecurityOutlinedIcon, { fontSize: 'small' }),
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/admin/egress',
        label: 'Network egress',
        requiredPermissions: ['egress.view'],
        icon: createElement(PublicOutlinedIcon, { fontSize: 'small' }),
        matchPaths: ['/app/admin/egress'],
        basicHidden: true,
        advancedOnly: true,
      },
    ],
  },
  {
    label: 'System',
    items: [
      {
        to: '/app/system',
        label: 'System status',
        requiredPermissions: [...SYSTEM_VIEW_PERMISSIONS],
        icon: createElement(MonitorHeartOutlinedIcon, { fontSize: 'small' }),
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/admin/home',
        label: 'Home settings',
        requiredPermissions: ['home.manage'],
        icon: createElement(HouseOutlinedIcon, { fontSize: 'small' }),
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/admin/audit',
        label: 'Audit log',
        requiredPermissions: ['audit.view'],
        icon: createElement(HistoryOutlinedIcon, { fontSize: 'small' }),
        basicHidden: true,
        advancedOnly: true,
      },
      {
        to: '/app/admin/storage',
        label: 'Object storage',
        requiredPermissions: ['home.manage'],
        icon: createElement(StorageOutlinedIcon, { fontSize: 'small' }),
        basicHidden: true,
        advancedOnly: true,
      },
    ],
  },
]
