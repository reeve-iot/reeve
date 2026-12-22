import { lazy, Suspense } from 'react'
import { LoadingSpinner } from '../features/ui/LoadingSpinner'
import { LAZY_ROUTE_LOADING_TESTID } from './lazyRouteLoading'

export const LazyDashboardPage = lazy(() =>
  import('../features/dashboard/DashboardPage').then((m) => ({ default: m.DashboardPage })),
)

export const LazyAutomationsPage = lazy(() =>
  import('../features/automations/AutomationsPage').then((m) => ({ default: m.AutomationsPage })),
)
export const LazyWorkflowsPage = lazy(() =>
  import('../features/automations/WorkflowsPage').then((m) => ({ default: m.WorkflowsPage })),
)
export const LazyWebhooksPage = lazy(() =>
  import('../features/automations/WebhooksPage').then((m) => ({ default: m.WebhooksPage })),
)

export const LazyHouseholdAdminPage = lazy(() =>
  import('../features/admin/HouseholdAdminPage').then((m) => ({ default: m.HouseholdAdminPage })),
)
export const LazyHomeSettingsPage = lazy(() =>
  import('../features/admin/HomeSettingsPage').then((m) => ({ default: m.HomeSettingsPage })),
)
export const LazyBabyMonitorPage = lazy(() =>
  import('../features/babyMonitor/BabyMonitorPage').then((m) => ({ default: m.BabyMonitorPage })),
)
export const LazyUsersPage = lazy(() =>
  import('../features/admin/UsersPage').then((m) => ({ default: m.UsersPage })),
)
export const LazyUserEditPage = lazy(() =>
  import('../features/admin/UserEditPage').then((m) => ({ default: m.UserEditPage })),
)
export const LazyRolesPage = lazy(() =>
  import('../features/admin/RolesPage').then((m) => ({ default: m.RolesPage })),
)
export const LazyOidcIntegrationPage = lazy(() =>
  import('../features/admin/integrations/OidcIntegrationPage').then((m) => ({ default: m.OidcIntegrationPage })),
)
export const LazySecretsPage = lazy(() =>
  import('../features/admin/integrations/SecretsPage').then((m) => ({ default: m.SecretsPage })),
)
export const LazyMatterBridgeOverviewPage = lazy(() =>
  import('../features/admin/matter-bridge/MatterBridgeOverviewPage').then((m) => ({ default: m.MatterBridgeOverviewPage })),
)
export const LazyMatterBridgeDevicesPage = lazy(() =>
  import('../features/admin/matter-bridge/MatterBridgeDevicesPage').then((m) => ({ default: m.MatterBridgeDevicesPage })),
)
export const LazyMatterBridgeEcosystemsPage = lazy(() =>
  import('../features/admin/matter-bridge/MatterBridgeEcosystemsPage').then((m) => ({ default: m.MatterBridgeEcosystemsPage })),
)
export const LazyMatterBridgeSetupHelpPage = lazy(() =>
  import('../features/admin/matter-bridge/MatterBridgeSetupHelpPage').then((m) => ({ default: m.MatterBridgeSetupHelpPage })),
)
export const LazyMediaPlaneOverviewPage = lazy(() =>
  import('../features/admin/media-plane/MediaPlaneOverviewPage').then((m) => ({ default: m.MediaPlaneOverviewPage })),
)
export const LazyMediaPlaneCamerasPage = lazy(() =>
  import('../features/admin/media-plane/MediaPlaneCamerasPage').then((m) => ({ default: m.MediaPlaneCamerasPage })),
)
export const LazyMediaPlaneTranscodingPage = lazy(() =>
  import('../features/admin/media-plane/MediaPlaneTranscodingPage').then((m) => ({ default: m.MediaPlaneTranscodingPage })),
)
export const LazyAuditLogPage = lazy(() =>
  import('../features/admin/AuditLogPage').then((m) => ({ default: m.AuditLogPage })),
)
export const LazyNetworkEgressPage = lazy(() =>
  import('../features/admin/NetworkEgressPage').then((m) => ({ default: m.NetworkEgressPage })),
)
export const LazyPluginsPage = lazy(() =>
  import('../features/admin/PluginsPage').then((m) => ({ default: m.PluginsPage })),
)
export const LazyPluginRepositoriesPage = lazy(() =>
  import('../features/admin/PluginRepositoriesPage').then((m) => ({ default: m.PluginRepositoriesPage })),
)
export const LazyPluginTrustedKeysPage = lazy(() =>
  import('../features/admin/PluginTrustedKeysPage').then((m) => ({ default: m.PluginTrustedKeysPage })),
)
export const LazyPluginPoolsPage = lazy(() =>
  import('../features/admin/PluginPoolsPage').then((m) => ({ default: m.PluginPoolsPage })),
)
export const LazyPluginPoolDetailPage = lazy(() =>
  import('../features/admin/PluginPoolDetailPage').then((m) => ({ default: m.PluginPoolDetailPage })),
)
export const LazyPluginRepositoryDetailPage = lazy(() =>
  import('../features/admin/PluginRepositoryDetailPage').then((m) => ({ default: m.PluginRepositoryDetailPage })),
)
export const LazyPluginMarketplacePage = lazy(() =>
  import('../features/admin/PluginMarketplacePage').then((m) => ({ default: m.PluginMarketplacePage })),
)
export const LazyPluginMarketplaceDetailPage = lazy(() =>
  import('../features/admin/PluginMarketplaceDetailPage').then((m) => ({ default: m.PluginMarketplaceDetailPage })),
)
export const LazyPluginDiagnosticsPage = lazy(() =>
  import('../features/admin/plugins/diagnostics/PluginDiagnosticsPage').then((m) => ({ default: m.PluginDiagnosticsPage })),
)
export const LazyWorkloadOrchestratorSettingsPage = lazy(() =>
  import('../features/workloads/settings/WorkloadOrchestratorSettingsPage'),
)
export const LazyWorkloadDeploymentPage = lazy(() => import('../features/workloads/deployment/WorkloadDeploymentRoute'))
export const LazyPluginViewPage = lazy(() =>
  import('../features/admin/plugins/views/PluginViewPage').then((m) => ({ default: m.PluginViewPage })),
)
export const LazySystemStatusPage = lazy(() =>
  import('../features/system/SystemStatusPage').then((m) => ({ default: m.SystemStatusPage })),
)
export const LazySystemOverviewTab = lazy(() =>
  import('../features/system/OverviewTab').then((m) => ({ default: m.OverviewTab })),
)
export const LazySystemAlertsTab = lazy(() =>
  import('../features/system/AlertsTab').then((m) => ({ default: m.AlertsTab })),
)
export const LazySystemClusterTab = lazy(() =>
  import('../features/system/ClusterTab').then((m) => ({ default: m.ClusterTab })),
)
export const LazySystemPluginsTab = lazy(() =>
  import('../features/system/PluginsWorkloadsTab').then((m) => ({ default: m.PluginsWorkloadsTab })),
)
export const LazySystemAutomationsTab = lazy(() =>
  import('../features/system/AutomationsDevicesTab').then((m) => ({ default: m.AutomationsDevicesTab })),
)
export const LazySystemSecurityTab = lazy(() =>
  import('../features/system/SecurityTab').then((m) => ({ default: m.SecurityTab })),
)
export const LazyStoragePage = lazy(() =>
  import('../features/admin/StoragePage').then((m) => ({ default: m.StoragePage })),
)
export const LazyResourceIndexesPage = lazy(() =>
  import('../features/admin/ResourceIndexesPage').then((m) => ({ default: m.ResourceIndexesPage })),
)
export const LazyExecutionListPage = lazy(() =>
  import('../features/admin/workflows/executions/ExecutionListPage').then((m) => ({ default: m.ExecutionListPage })),
)
export const LazyExecutionDetailPage = lazy(() =>
  import('../features/admin/workflows/executions/ExecutionDetailPage').then((m) => ({ default: m.ExecutionDetailPage })),
)

export const LazyUtilityMetersPage = lazy(() => import('../features/utility/UtilityMetersPage'))
export const LazyTariffPlansPage = lazy(() => import('../features/utility/TariffPlansPage'))
export const LazyTariffPlanDetailPage = lazy(() => import('../features/utility/TariffPlanDetailPage'))

export const LazyBlueprintRepositoriesPage = lazy(() =>
  import('../features/blueprints/BlueprintRepositoriesPage').then((m) => ({ default: m.BlueprintRepositoriesPage })),
)
export const LazyBlueprintCatalogPage = lazy(() =>
  import('../features/blueprints/BlueprintCatalogPage').then((m) => ({ default: m.BlueprintCatalogPage })),
)
export const LazyBlueprintMarketplacePage = lazy(() =>
  import('../features/blueprints/marketplace/BlueprintMarketplacePage').then((m) => ({ default: m.BlueprintMarketplacePage })),
)
export const LazyBlueprintDetailPage = lazy(() =>
  import('../features/blueprints/marketplace/BlueprintDetailPage').then((m) => ({ default: m.BlueprintDetailPage })),
)
export const LazyInstalledBlueprintsPage = lazy(() =>
  import('../features/blueprints/marketplace/InstalledBlueprintsPage').then((m) => ({ default: m.InstalledBlueprintsPage })),
)
export const LazyWidgetRepositoriesPage = lazy(() =>
  import('../features/widgets/WidgetRepositoriesPage').then((m) => ({ default: m.WidgetRepositoriesPage })),
)
export const LazyWidgetCatalogPage = lazy(() =>
  import('../features/widgets/WidgetCatalogPage').then((m) => ({ default: m.WidgetCatalogPage })),
)
export const LazyWidgetGalleryPage = lazy(() =>
  import('../features/widgets/gallery/WidgetGalleryPage').then((m) => ({ default: m.WidgetGalleryPage })),
)
export const LazyWidgetDetailPage = lazy(() =>
  import('../features/widgets/gallery/WidgetDetailPage').then((m) => ({ default: m.WidgetDetailPage })),
)
export const LazyInstalledWidgetsPage = lazy(() =>
  import('../features/widgets/gallery/InstalledWidgetsPage').then((m) => ({ default: m.InstalledWidgetsPage })),
)

export function LazyPage({ children }: { children: React.ReactNode }) {
  return (
    <Suspense fallback={<LoadingSpinner data-testid={LAZY_ROUTE_LOADING_TESTID} />}>
      {children}
    </Suspense>
  )
}
