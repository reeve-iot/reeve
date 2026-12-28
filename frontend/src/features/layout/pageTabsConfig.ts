import { INTEGRATION_VIEW_PERMISSIONS } from '../auth/authStore'
import type { PageTabDescriptor } from './PageTabs'

export const PLUGIN_TABS: PageTabDescriptor[] = [
  {
    label: 'Installed',
    to: '/app/admin/plugins',
    requiredPermissions: INTEGRATION_VIEW_PERMISSIONS,
  },
  {
    label: 'Marketplace',
    to: '/app/admin/plugin-marketplace',
    matchPaths: ['/app/admin/plugin-marketplace'],
    requiredPermissions: ['integrations.read', ...INTEGRATION_VIEW_PERMISSIONS],
  },
  {
    label: 'Repositories',
    to: '/app/admin/plugin-repositories',
    matchPaths: ['/app/admin/plugin-repositories'],
    requiredPermissions: INTEGRATION_VIEW_PERMISSIONS,
  },
  {
    label: 'Trusted keys',
    to: '/app/admin/plugin-trusted-keys',
    matchPaths: ['/app/admin/plugin-trusted-keys'],
    requiredPermissions: INTEGRATION_VIEW_PERMISSIONS,
  },
  {
    label: 'Pools',
    to: '/app/admin/plugin-pools',
    matchPaths: ['/app/admin/plugin-pools'],
    requiredPermissions: INTEGRATION_VIEW_PERMISSIONS,
  },
]

export const MATTER_BRIDGE_TABS: PageTabDescriptor[] = [
  {
    label: 'Overview',
    to: '/app/admin/matter-bridge',
    matchPaths: ['/app/admin/matter-bridge'],
    requiredPermissions: INTEGRATION_VIEW_PERMISSIONS,
  },
  {
    label: 'Devices',
    to: '/app/admin/matter-bridge/devices',
    matchPaths: ['/app/admin/matter-bridge/devices'],
    requiredPermissions: INTEGRATION_VIEW_PERMISSIONS,
  },
  {
    label: 'Ecosystems',
    to: '/app/admin/matter-bridge/ecosystems',
    matchPaths: ['/app/admin/matter-bridge/ecosystems'],
    requiredPermissions: INTEGRATION_VIEW_PERMISSIONS,
  },
  {
    label: 'Setup help',
    to: '/app/admin/matter-bridge/setup',
    matchPaths: ['/app/admin/matter-bridge/setup'],
    requiredPermissions: INTEGRATION_VIEW_PERMISSIONS,
  },
]

export const MEDIA_PLANE_TABS: PageTabDescriptor[] = [
  {
    label: 'Overview',
    to: '/app/admin/media-plane',
    matchPaths: ['/app/admin/media-plane'],
    requiredPermissions: ['cameras.media.view'],
  },
  {
    label: 'Cameras',
    to: '/app/admin/media-plane/cameras',
    matchPaths: ['/app/admin/media-plane/cameras'],
    requiredPermissions: ['cameras.media.view'],
  },
  {
    label: 'Transcoding',
    to: '/app/admin/media-plane/transcoding',
    matchPaths: ['/app/admin/media-plane/transcoding'],
    requiredPermissions: ['cameras.media.view'],
  },
]

export const BLUEPRINT_TABS: PageTabDescriptor[] = [
  {
    label: 'Catalog',
    to: '/app/blueprints',
    requiredPermissions: ['blueprints.install'],
  },
  {
    label: 'Marketplace',
    to: '/app/blueprints/marketplace',
    matchPaths: ['/app/blueprints/marketplace'],
    requiredPermissions: ['blueprints.install'],
  },
  {
    label: 'Installed',
    to: '/app/blueprints/installed',
    requiredPermissions: ['blueprints.install'],
  },
  {
    label: 'Repositories',
    to: '/app/admin/blueprints/repositories',
    requiredPermissions: ['blueprints.repositories.manage'],
  },
]

export const WIDGET_TABS: PageTabDescriptor[] = [
  {
    label: 'Catalog',
    to: '/app/widgets',
    requiredPermissions: ['widgets.install'],
  },
  {
    label: 'Gallery',
    to: '/app/widgets/gallery',
    matchPaths: ['/app/widgets/gallery'],
    requiredPermissions: ['widgets.install'],
  },
  {
    label: 'Installed',
    to: '/app/widgets/installed',
    requiredPermissions: ['widgets.install'],
  },
  {
    label: 'Repositories',
    to: '/app/admin/widgets/repositories',
    requiredPermissions: ['widgets.repositories.manage'],
  },
]

export const WORKFLOW_TABS: PageTabDescriptor[] = [
  {
    label: 'Workflows',
    to: '/app/workflows',
    requiredPermissions: ['automations.manage'],
  },
  {
    label: 'Executions',
    to: '/app/admin/workflows/executions',
    matchPaths: ['/app/admin/workflows/executions'],
    requiredPermissions: ['automations.manage'],
  },
  {
    label: 'Webhooks',
    to: '/app/automations/webhooks',
    requiredPermissions: ['automations.manage'],
  },
]

export const ACCESS_TABS: PageTabDescriptor[] = [
  {
    label: 'Users',
    to: '/app/admin/users',
    matchPaths: ['/app/admin/users'],
    requiredPermissions: ['users.manage'],
  },
  {
    label: 'Roles',
    to: '/app/admin/roles',
    requiredPermissions: ['roles.manage'],
  },
]

export const LOGICAL_DEVICE_TABS: PageTabDescriptor[] = [
  {
    label: 'Devices',
    to: '/app/logical-devices',
    matchPaths: ['/app/logical-devices'],
  },
  {
    label: 'Discovered',
    to: '/app/discovered-devices',
    matchPaths: ['/app/discovered-devices'],
    requiredPermissions: ['integrations.manage'],
  },
  {
    label: 'Merge suggestions',
    to: '/app/merge-suggestions',
    requiredPermissions: ['devices.manage'],
  },
]

export const AUTOMATION_TABS: PageTabDescriptor[] = [
  {
    label: 'Rules',
    to: '/app/automations',
    matchPaths: ['/app/automations'],
    requiredPermissions: ['automations.manage'],
  },
  {
    label: 'Helpers',
    to: '/app/settings/helpers',
    requiredPermissions: ['helpers.manage'],
  },
]
