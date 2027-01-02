import { useState } from 'react'
import { useParams, useNavigate } from 'react-router-dom'
import { useMutation } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Container from '@mui/material/Container'
import Stack from '@mui/material/Stack'
import Tab from '@mui/material/Tab'
import Tabs from '@mui/material/Tabs'
import Typography from '@mui/material/Typography'
import EditOutlinedIcon from '@mui/icons-material/EditOutlined'
import ArrowBackIcon from '@mui/icons-material/ArrowBack'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { TariffVariablesList } from './components/TariffVariablesList'
import { TariffComponentsEditor } from './components/TariffComponentsEditor'
import { TariffFormulaEditor } from './components/TariffFormulaEditor'
import { FormulaPreview } from './components/FormulaPreview'
import { RecordedUsagePreview } from './components/RecordedUsagePreview'
import { PageHeader } from '../../components/PageHeader'
import { TariffPlanDialog } from './components/TariffPlanDialog'
import type { CreateTariffPlanRequest } from '../../contracts/utilityContracts'
import { useSeedQuery } from '../../lib/useSeedQuery'
import { queryClient } from '../../lib/queryClient'
import { RetryButton } from '../../components/RetryButton'

export default function TariffPlanDetailPage() {
  const { id } = useParams<{ id: string }>()
  const navigate = useNavigate()
  const [tab, setTab] = useState(0)
  const [editing, setEditing] = useState(false)

  const {
    data: plan,
    isLoading,
    isError,
    error,
    refetch,
  } = useSeedQuery({
    queryKey: queryKeys.utility.tariff(id ?? ''),
    queryFn: ({ signal }) => apiClient.utility.tariffs.get(id!, signal),
    enabled: !!id,
  })

  const updateMutation = useMutation({
    mutationFn: (data: CreateTariffPlanRequest) => apiClient.utility.tariffs.update(id!, data),
    onSuccess: (saved) => {
      queryClient.setQueryData(queryKeys.utility.tariff(saved.id), saved)
      setEditing(false)
    },
  })

  if (isLoading) return <Box sx={{ p: 4 }}>Loading...</Box>
  if (isError) {
    return (
      <Container maxWidth="lg" sx={{ py: 4 }}>
        <Alert severity="error" action={<RetryButton onRetry={refetch} />}>
          Failed to load tariff plan: {error instanceof Error ? error.message : 'Unknown error'}
        </Alert>
      </Container>
    )
  }
  if (!plan) return <Box sx={{ p: 4 }}>Tariff plan not found.</Box>

  return (
    <Container maxWidth="lg" sx={{ py: 4 }}>
      <Button
        size="small"
        startIcon={<ArrowBackIcon />}
        onClick={() => navigate('/app/utility/tariffs')}
        sx={{ mb: 1, ml: -2 }}
      >
        Tariff plans
      </Button>
      <Box sx={{ mb: 3 }}>
        <PageHeader
          title={plan.name}
          subtitle={`${plan.utilityType} · ${plan.mode === 'SimpleComponents' ? 'Simple mode' : 'Advanced formula mode'}`}
        />
        <Stack direction="row" spacing={2} sx={{ alignItems: 'center', mt: 1, flexWrap: 'wrap' }}>
          <Typography variant="body2" color="textSecondary" data-testid="tariff-plan-settings">
            {`Billing period starts on day ${plan.billingPeriodStartDay} of the month · Currency ${plan.currency}`}
          </Typography>
          <Button size="small" startIcon={<EditOutlinedIcon />} onClick={() => setEditing(true)}>
            Edit plan settings
          </Button>
        </Stack>
      </Box>

      <Box sx={{ borderBottom: 1, borderColor: 'divider', mb: 3 }}>
        <Tabs value={tab} onChange={(_, v) => setTab(v)}>
          <Tab label="Configuration" />
          <Tab label="Variables" />
          <Tab label="Preview & test" />
        </Tabs>
      </Box>

      {tab === 0 && (
        <Box>
          {plan.mode === 'SimpleComponents' ? (
            <TariffComponentsEditor plan={plan} />
          ) : (
            <TariffFormulaEditor plan={plan} />
          )}
        </Box>
      )}

      {tab === 1 && (
        <TariffVariablesList plan={plan} />
      )}

      {tab === 2 && (
        <Stack spacing={3}>
          {plan.mode === 'AdvancedFormula' && <FormulaPreview plan={plan} />}
          <RecordedUsagePreview plan={plan} />
        </Stack>
      )}
      {editing && (
        <TariffPlanDialog
          open
          onClose={() => {
            setEditing(false)
            updateMutation.reset()
          }}
          onSave={(data) => updateMutation.mutate(data)}
          initialData={plan}
          saving={updateMutation.isPending}
          saveError={
            updateMutation.isError
              ? `The plan settings were not saved: ${updateMutation.error instanceof Error ? updateMutation.error.message : 'unknown error'}`
              : null
          }
        />
      )}
    </Container>
  )
}
