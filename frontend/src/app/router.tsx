import { Navigate, type RouteObject } from 'react-router-dom'
import { RemountByParam } from './RemountByParam'
import { LogicalDeviceRedirect } from './LogicalDeviceRedirect'
import { AppLayout, BasicEnergyRoute } from '../features/layout/AppLayout'
import { PendingPasswordChangeRoute, PublicOnlyRoute, RequireAuth } from '../features/auth/RequireAuth'
import { LoginPage } from '../features/auth/LoginPage'
import { RequirePermission } from '../features/auth/RequirePermission'
import { ChangePasswordPage } from '../features/auth/ChangePasswordPage'
import { BackupCodesLowPage } from '../features/auth/BackupCodesLowPage'
import { OidcCallbackPage } from '../features/auth/OidcCallbackPage'
import { TokensPage } from '../features/auth/TokensPage'
import { SecuritySettingsPage } from '../features/auth/SecuritySettingsPage'
import { LandingRoute } from '../features/home/LandingRoute'
import { CameraEmbedPage } from '../features/devices/camera/CameraEmbedPage'
import { FullPageMessage } from '../features/ui/States'
import { RouteErrorPage } from './RouteErrorPage'
import { ScenesPage } from '../features/scenes/ScenesPage'
import { BasicScenesPage } from '../features/scenes/BasicScenesPage'
import { BasicMapPage } from '../features/geofences/BasicMapPage'
import { BasicAutomationsPage } from '../features/automations/BasicAutomationsPage'
import { ModeRoute } from '../features/viewMode/ModeRoute'
import { PhysicalDevicesPage } from '../features/devices/physical/PhysicalDevicesPage'
import { PhysicalDeviceDetailPage } from '../features/devices/physical/PhysicalDeviceDetailPage'
import { LogicalDevicesPage } from '../features/devices/logical/LogicalDevicesPage'
import { LogicalDeviceDetailPage } from '../features/devices/logical/LogicalDeviceDetailPage'
import { MergeSuggestionsPage } from '../features/devices/logical/MergeSuggestionsPage'
import { DiscoveredDevicesPage } from '../features/devices/logical/DiscoveredDevicesPage'
import { GeofencesPage } from '../features/geofences/GeofencesPage'
import { HelpersPage } from '../features/helpers/HelpersPage'
import { PrivacyPolicyPage } from '../features/ui/PrivacyPolicyPage'
import {
  LazyPage,
  LazyDashboardPage,
  LazyAutomationsPage,
  LazyWorkflowsPage,
  LazyWebhooksPage,
  LazyHouseholdAdminPage,
  LazyHomeSettingsPage,
  LazyBabyMonitorPage,
  LazyUsersPage,
  LazyUserEditPage,
  LazyRolesPage,
  LazyOidcIntegrationPage,
  LazySecretsPage,
  LazyMatterBridgeOverviewPage,
  LazyMatterBridgeDevicesPage,
  LazyMatterBridgeEcosystemsPage,
  LazyMatterBridgeSetupHelpPage,
  LazyMediaPlaneOverviewPage,
  LazyMediaPlaneCamerasPage,
  LazyMediaPlaneTranscodingPage,
  LazyAuditLogPage,
  LazyNetworkEgressPage,
  LazyPluginsPage,
  LazyPluginRepositoriesPage,
  LazyPluginTrustedKeysPage,
  LazyPluginPoolsPage,
  LazyPluginPoolDetailPage,
  LazyPluginRepositoryDetailPage,
  LazyPluginMarketplacePage,
  LazyPluginMarketplaceDetailPage,
  LazyPluginDiagnosticsPage,
  LazyWorkloadOrchestratorSettingsPage,
  LazyWorkloadDeploymentPage,
  LazyPluginViewPage,
  LazySystemStatusPage,
  LazySystemOverviewTab,
  LazySystemAlertsTab,
  LazySystemClusterTab,
  LazySystemAutomationsTab,
  LazySystemPluginsTab,
  LazySystemSecurityTab,
  LazyStoragePage,
  LazyResourceIndexesPage,
  LazyExecutionListPage,
  LazyExecutionDetailPage,
  LazyUtilityMetersPage,
  LazyTariffPlansPage,
  LazyTariffPlanDetailPage,
  LazyBlueprintRepositoriesPage,
  LazyBlueprintCatalogPage,
  LazyBlueprintMarketplacePage,
  LazyBlueprintDetailPage,
  LazyInstalledBlueprintsPage,
  LazyWidgetRepositoriesPage,
  LazyWidgetCatalogPage,
  LazyWidgetGalleryPage,
  LazyWidgetDetailPage,
  LazyInstalledWidgetsPage,
} from './lazyRoutes'

const routes: RouteObject[] = [
  {
    path: '/',
    element: <Navigate to="/app" replace />,
  },
  {
    element: <PublicOnlyRoute />,
    children: [
      {
        path: '/login',
        element: <LoginPage />,
      },
    ],
  },
  {
    element: <PendingPasswordChangeRoute />,
    children: [
      {
        path: '/change-password',
        element: <ChangePasswordPage />,
      },
    ],
  },
  {
    path: '/oidc/callback',
    element: <OidcCallbackPage />,
  },
  {
    element: <RequireAuth />,
    children: [
      {
        path: '/backup-codes-low',
        element: <BackupCodesLowPage />,
      },
    ],
  },
  {
    path: '/app',
    element: <RequireAuth />,
    children: [
      {
        element: <AppLayout />,
        children: [{ errorElement: <RouteErrorPage scope="page" />, children: [
          {
            index: true,
            element: <LandingRoute />,
          },
          {
            path: 'dashboard',
            element: <LazyPage><LazyDashboardPage /></LazyPage>,
          },
          {
            path: 'devices',
            element: <PhysicalDevicesPage />,
          },
          {
            path: 'devices/sources/:sourceId',
            element: <PhysicalDeviceDetailPage />,
          },
          {
            path: 'devices/:deviceId',
            element: <LogicalDeviceRedirect />,
          },
          {
            path: 'logical-devices',
            element: <LogicalDevicesPage />,
          },
          {
            path: 'logical-devices/:id',
            element: <LogicalDeviceDetailPage />,
          },
          {
            path: 'discovered-devices',
            element: (
              <RequirePermission anyOf={['integrations.manage']} redirectTo="/app/logical-devices">
                <DiscoveredDevicesPage />
              </RequirePermission>
            ),
          },
          {
            path: 'merge-suggestions',
            element: (
              <RequirePermission anyOf={['devices.manage']} redirectTo="/app/logical-devices">
                <MergeSuggestionsPage />
              </RequirePermission>
            ),
          },
          {
            path: 'scenes',
            element: <ModeRoute basic={<BasicScenesPage />} advanced={<ScenesPage />} />,
          },
          {
            path: 'automations',
            element: (
              <ModeRoute
                basic={<BasicAutomationsPage />}
                advanced={<LazyPage><LazyAutomationsPage /></LazyPage>}
              />
            ),
          },
          {
            path: 'geofences',
            element: <ModeRoute basic={<BasicMapPage />} advanced={<GeofencesPage />} />,
          },
          {
            path: 'automations/new',
            element: (
              <ModeRoute
                basic={<Navigate to="/app/automations" replace />}
                advanced={<LazyPage><LazyAutomationsPage /></LazyPage>}
              />
            ),
          },
          {
            path: 'automations/:id',
            element: (
              <ModeRoute
                basic={<Navigate to="/app/automations" replace />}
                advanced={<LazyPage><LazyAutomationsPage /></LazyPage>}
              />
            ),
          },
          {
            path: 'automations/webhooks',
            element: <LazyPage><LazyWebhooksPage /></LazyPage>,
          },
          {
            path: 'workflows',
            element: <LazyPage><LazyWorkflowsPage /></LazyPage>,
          },
          {
            path: 'energy',
            element: <BasicEnergyRoute />,
          },
          {
            path: 'utility/meters',
            element: <LazyPage><LazyUtilityMetersPage /></LazyPage>,
          },
          {
            path: 'utility/tariffs',
            element: <LazyPage><LazyTariffPlansPage /></LazyPage>,
          },
          {
            path: 'utility/tariffs/:id',
            element: <LazyPage><LazyTariffPlanDetailPage /></LazyPage>,
          },
          {
            path: 'blueprints',
            element: <LazyPage><LazyBlueprintCatalogPage /></LazyPage>,
          },
          {
            path: 'blueprints/marketplace',
            element: <LazyPage><LazyBlueprintMarketplacePage /></LazyPage>,
          },
          {
            path: 'blueprints/marketplace/:repositoryId/:blueprintSlug',
            element: <LazyPage><LazyBlueprintDetailPage /></LazyPage>,
          },
          {
            path: 'blueprints/installed',
            element: <LazyPage><LazyInstalledBlueprintsPage /></LazyPage>,
          },
          {
            path: 'widgets',
            element: <LazyPage><LazyWidgetCatalogPage /></LazyPage>,
          },
          {
            path: 'widgets/gallery',
            element: <LazyPage><LazyWidgetGalleryPage /></LazyPage>,
          },
          {
            path: 'widgets/gallery/:repositoryId/:widgetId',
            element: <LazyPage><LazyWidgetDetailPage /></LazyPage>,
          },
          {
            path: 'widgets/installed',
            element: <LazyPage><LazyInstalledWidgetsPage /></LazyPage>,
          },
          {
            path: 'admin/blueprints/repositories',
            element: <LazyPage><LazyBlueprintRepositoriesPage /></LazyPage>,
          },
          {
            path: 'admin/resource-indexes',
            element: <LazyPage><LazyResourceIndexesPage /></LazyPage>,
          },
          {
            path: 'admin/widgets/repositories',
            element: <LazyPage><LazyWidgetRepositoriesPage /></LazyPage>,
          },
          {
            path: 'admin/household',
            element: <LazyPage><LazyHouseholdAdminPage /></LazyPage>,
          },
          {
            path: 'admin/home',
            element: <LazyPage><LazyHomeSettingsPage /></LazyPage>,
          },
          {
            path: 'baby-monitor',
            element: <LazyPage><LazyBabyMonitorPage /></LazyPage>,
          },
          {
            path: 'admin/users',
            element: <LazyPage><LazyUsersPage /></LazyPage>,
          },
          {
            path: 'admin/users/:userId',
            element: <LazyPage><LazyUserEditPage /></LazyPage>,
          },
          {
            path: 'admin/roles',
            element: <LazyPage><LazyRolesPage /></LazyPage>,
          },
          {
            path: 'admin/integrations',
            element: <Navigate to="/app/admin/integrations/oidc" replace />,
          },
          {
            path: 'admin/integrations/oidc',
            element: <LazyPage><LazyOidcIntegrationPage /></LazyPage>,
          },
          {
            path: 'admin/integrations/secrets',
            element: <LazyPage><LazySecretsPage /></LazyPage>,
          },
          {
            path: 'admin/integrations/workload-orchestrator',
            element: <LazyPage><LazyWorkloadOrchestratorSettingsPage /></LazyPage>,
          },
          {
            path: 'admin/matter-bridge',
            element: <LazyPage><LazyMatterBridgeOverviewPage /></LazyPage>,
          },
          {
            path: 'admin/matter-bridge/devices',
            element: <LazyPage><LazyMatterBridgeDevicesPage /></LazyPage>,
          },
          {
            path: 'admin/matter-bridge/ecosystems',
            element: <LazyPage><LazyMatterBridgeEcosystemsPage /></LazyPage>,
          },
          {
            path: 'admin/matter-bridge/setup',
            element: <LazyPage><LazyMatterBridgeSetupHelpPage /></LazyPage>,
          },
          {
            path: 'admin/media-plane',
            element: <LazyPage><LazyMediaPlaneOverviewPage /></LazyPage>,
          },
          {
            path: 'admin/media-plane/cameras',
            element: <LazyPage><LazyMediaPlaneCamerasPage /></LazyPage>,
          },
          {
            path: 'admin/media-plane/transcoding',
            element: <LazyPage><LazyMediaPlaneTranscodingPage /></LazyPage>,
          },
          {
            path: 'admin/audit',
            element: <LazyPage><LazyAuditLogPage /></LazyPage>,
          },
          {
            path: 'admin/egress',
            element: <LazyPage><LazyNetworkEgressPage /></LazyPage>,
          },
          {
            path: 'admin/plugins/:instanceId/diagnostics',
            element: <LazyPage><LazyPluginDiagnosticsPage /></LazyPage>,
          },
          {
            path: 'admin/plugins/:instanceId/deployment',
            element: <LazyPage><LazyWorkloadDeploymentPage /></LazyPage>,
          },
          {
            path: 'admin/plugins/:instanceId/view/:viewId',
            element: (
              <RequirePermission anyOf={['integrations.manage']} redirectTo="/app/admin/plugins">
                <LazyPage><LazyPluginViewPage /></LazyPage>
              </RequirePermission>
            ),
          },
          {
            path: 'admin/plugins',
            element: <LazyPage><LazyPluginsPage /></LazyPage>,
          },
          {
            path: 'settings/tokens',
            element: <TokensPage />,
          },
          {
            path: 'settings/security',
            element: <SecuritySettingsPage />,
          },
          {
            path: 'settings/helpers',
            element: <HelpersPage />,
          },
          {
            path: 'admin/plugin-repositories',
            element: <LazyPage><LazyPluginRepositoriesPage /></LazyPage>,
          },
          {
            path: 'admin/plugin-trusted-keys',
            element: <LazyPage><LazyPluginTrustedKeysPage /></LazyPage>,
          },
          {
            path: 'admin/plugin-pools',
            element: <LazyPage><LazyPluginPoolsPage /></LazyPage>,
          },
          {
            path: 'admin/plugin-pools/:id',
            element: <LazyPage><LazyPluginPoolDetailPage /></LazyPage>,
          },
          {
            path: 'admin/plugin-repositories/:id',
            element: <LazyPage><LazyPluginRepositoryDetailPage /></LazyPage>,
          },
          {
            path: 'admin/plugin-marketplace',
            element: <LazyPage><LazyPluginMarketplacePage /></LazyPage>,
          },
          {
            path: 'admin/plugin-marketplace/:id',
            element: (
              <RemountByParam param="id">
                <LazyPage><LazyPluginMarketplaceDetailPage /></LazyPage>
              </RemountByParam>
            ),
          },
          {
            path: 'system',
            element: <LazyPage><LazySystemStatusPage /></LazyPage>,
            children: [
              { index: true, element: <LazyPage><LazySystemOverviewTab /></LazyPage> },
              { path: 'alerts', element: <LazyPage><LazySystemAlertsTab /></LazyPage> },
              { path: 'cluster', element: <LazyPage><LazySystemClusterTab /></LazyPage> },
              { path: 'plugins', element: <LazyPage><LazySystemPluginsTab /></LazyPage> },
              { path: 'automations', element: <LazyPage><LazySystemAutomationsTab /></LazyPage> },
              { path: 'security', element: <LazyPage><LazySystemSecurityTab /></LazyPage> },
              { path: '*', element: <Navigate to="/app/system" replace /> },
            ],
          },
          {
            path: 'admin/storage',
            element: <LazyPage><LazyStoragePage /></LazyPage>,
          },
          {
            path: 'admin/workflows/executions',
            element: <LazyPage><LazyExecutionListPage /></LazyPage>,
          },
          {
            path: 'admin/workflows/executions/:executionId',
            element: <LazyPage><LazyExecutionDetailPage /></LazyPage>,
          },
          {
            path: '*',
            element: (
              <FullPageMessage
                title="Page not found"
                description="This view does not exist. Pick a destination from the sidebar."
              />
            ),
          },
        ] }],
      },
    ],
  },
  {
    path: '/embed/camera/:deviceId',
    element: <CameraEmbedPage />,
  },
  {
    path: '/privacy-policy',
    element: <PrivacyPolicyPage />,
  },
  {
    path: '*',
    element: <FullPageMessage title="Page not found" description="This address does not match any page. Go to the dashboard to continue." />,
  },
]

export const appRoutes: RouteObject[] = routes.map((route) => ({ errorElement: <RouteErrorPage scope="screen" />, ...route }))
