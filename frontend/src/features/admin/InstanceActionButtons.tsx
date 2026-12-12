import { useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import Button from '@mui/material/Button'
import Menu from '@mui/material/Menu'
import MenuItem from '@mui/material/MenuItem'
import Snackbar from '@mui/material/Snackbar'
import Stack from '@mui/material/Stack'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import type { ConfigFlowStep } from '../../contracts/generated/configFlow'
import type { PluginInstanceResponse } from '../../contracts/generated/plugins'
import { ConfigFlowDialog } from './ConfigFlowDialog'

export interface InstanceActionButtonsProps {
  instance: PluginInstanceResponse
}

interface ActionItem {
  key: string
  label: string
  disabled: boolean
  onClick: () => void
}

type ActionInstance = NonNullable<PluginInstanceResponse['instanceActions']>[number]

function actionItemOf(
  action: ActionInstance,
  instanceId: string,
  testNotificationMutation: { isPending: boolean; mutate: (instanceId: string) => void },
  startActionFlowMutation: {
    isPending: boolean
    variables: { actionId: string; label: string } | undefined
    mutate: (variables: { actionId: string; label: string }) => void
  },
): ActionItem | null {
  if (action.kind === 'TestNotification') {
    return {
      key: 'TestNotification',
      label: testNotificationMutation.isPending ? 'Sending…' : action.label,
      disabled: testNotificationMutation.isPending,
      onClick: () => testNotificationMutation.mutate(instanceId),
    }
  }
  if (action.kind !== 'Flow') return null
  const actionId = action.actionId
  if (!actionId) return null
  if (action.requiredClientCapability) return null
  const isStarting =
    startActionFlowMutation.isPending &&
    startActionFlowMutation.variables?.actionId === actionId
  return {
    key: actionId,
    label: isStarting ? 'Starting…' : action.label,
    disabled: isStarting,
    onClick: () => startActionFlowMutation.mutate({ actionId, label: action.label }),
  }
}

function renderActionItems(
  items: ActionItem[],
  menuAnchor: HTMLElement | null,
  setMenuAnchor: (anchor: HTMLElement | null) => void,
) {
  if (items.length === 1) {
    return (
    <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap' }}>
      <Button
        variant="outlined"
        size="small"
        disabled={items[0].disabled}
        onClick={items[0].onClick}
      >
        {items[0].label}
      </Button>
    </Stack>
    )
  }
  if (items.length > 1) {
    return (
    <>
      <Button
        variant="outlined"
        size="small"
        endIcon={<ExpandMoreIcon />}
        aria-haspopup="menu"
        aria-expanded={Boolean(menuAnchor)}
        aria-controls={menuAnchor ? 'instance-actions-menu' : undefined}
        onClick={(e) => setMenuAnchor(e.currentTarget)}
      >
        Actions
      </Button>
      <Menu
        id="instance-actions-menu"
        anchorEl={menuAnchor}
        open={Boolean(menuAnchor)}
        onClose={() => setMenuAnchor(null)}
      >
        {items.map((item) => (
          <MenuItem
            key={item.key}
            disabled={item.disabled}
            onClick={() => {
              setMenuAnchor(null)
              item.onClick()
            }}
          >
            {item.label}
          </MenuItem>
        ))}
      </Menu>
    </>
    )
  }
  return null
}

export function InstanceActionButtons({ instance }: InstanceActionButtonsProps) {
  const [testNotificationFeedback, setTestNotificationFeedback] = useState<string | null>(null)
  const [actionFlowState, setActionFlowState] = useState<
    | { actionId: string; label: string; flowId: string; step: ConfigFlowStep }
    | null
  >(null)
  const [actionFlowError, setActionFlowError] = useState<string | null>(null)
  const [menuAnchor, setMenuAnchor] = useState<null | HTMLElement>(null)

  const testNotificationMutation = useMutation({
    mutationFn: (instanceId: string) =>
      apiClient.integrations.testNotification(instanceId, {
        title: 'Test Notification',
        message: 'This is a test message from Reeve.',
        level: 'info',
      }),
    onSuccess: (response) => {
      const successCount = response.results.filter((r) => r.success).length
      const totalCount = response.results.length
      setTestNotificationFeedback(`Test sent: ${successCount}/${totalCount} channel(s) succeeded.`)
    },
    onError: (error) => {
      setTestNotificationFeedback(`Error: ${error instanceof Error ? error.message : 'Unknown error'}`)
    },
  })

  const startActionFlowMutation = useMutation({
    mutationFn: ({ actionId, label }: { actionId: string; label: string }) =>
      apiClient.actionFlow.start(instance.id, actionId).then((response) => ({ response, actionId, label })),
    onSuccess: ({ response, actionId, label }) => {
      setActionFlowError(null)
      setActionFlowState({ actionId, label, flowId: response.flowId, step: response.step })
    },
    onError: (error) => {
      setActionFlowError(error instanceof Error ? error.message : 'Failed to start action flow.')
    },
  })

  const actions = instance.instanceActions ?? []

  const items: ActionItem[] = []
  for (const action of actions) {
    const item = actionItemOf(action, instance.id, testNotificationMutation, startActionFlowMutation)
    if (item !== null) items.push(item)
  }

  return (
    <>
      {renderActionItems(items, menuAnchor, setMenuAnchor)}

      {actionFlowState ? (
        <ConfigFlowDialog
          open={true}
          pluginTypeId={instance.pluginTypeId}
          pluginDisplayName={instance.pluginDisplayName}
          title={actionFlowState.label}
          initialFlow={{ flowId: actionFlowState.flowId, step: actionFlowState.step }}
          restartFlow={() => apiClient.actionFlow.start(instance.id, actionFlowState.actionId)}
          onClose={() => setActionFlowState(null)}
          onComplete={() => {
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
          }}
          consent={null}
        />
      ) : null}

      {actionFlowError ? (
        <Snackbar
          open={!!actionFlowError}
          autoHideDuration={6000}
          onClose={() => setActionFlowError(null)}
          message={actionFlowError}
        />
      ) : null}

      {testNotificationFeedback ? (
        <Snackbar
          open={!!testNotificationFeedback}
          autoHideDuration={6000}
          onClose={() => setTestNotificationFeedback(null)}
          message={testNotificationFeedback}
        />
      ) : null}
    </>
  )
}
