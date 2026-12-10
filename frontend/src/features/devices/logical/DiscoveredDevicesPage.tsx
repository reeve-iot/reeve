import { useNavigate } from 'react-router-dom'
import Stack from '@mui/material/Stack'
import { PageHeader } from '../../../components/PageHeader'
import { PageTabs } from '../../layout/PageTabs'
import { LOGICAL_DEVICE_TABS } from '../../layout/pageTabsConfig'
import { DiscoveredDevicesSection } from '../../plugins/discovery/DiscoveredDevicesSection'

export function DiscoveredDevicesPage() {
  const navigate = useNavigate()

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <PageTabs tabs={LOGICAL_DEVICE_TABS} ariaLabel="Logical devices sections" />
      <PageHeader
        title="Discovered devices"
        subtitle="Devices found on your network that are not yet added as integrations."
        help="Add the matching plugin to start controlling them."
      />

      <DiscoveredDevicesSection
        hideIntro
        onConfigureWithPlugin={(pluginTypeId, prefillConfig) => {
          void navigate('/app/admin/plugins', {
            state: { configurePluginTypeId: pluginTypeId, prefillConfig: prefillConfig ?? null },
          })
        }}
      />
    </Stack>
  )
}
