import { useCallback, useMemo } from 'react'
import { useQueries, type UseQueryResult } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { WorkflowResponse } from '../../contracts/automationContracts'
import { readStoredBlocks, type StoredBlock } from './workflow-editor/utils/storedBlocks'

const NO_BLOCKS: StoredBlock[] = []

export function useStoredBlocks(workflowIds: readonly string[]): (workflowId: string) => StoredBlock[] {
  const wanted = JSON.stringify([...new Set(workflowIds)].sort((left, right) => left.localeCompare(right)))
  const ids = useMemo(() => JSON.parse(wanted) as string[], [wanted])
  const combine = useCallback(
    (results: UseQueryResult<WorkflowResponse>[]) =>
      new Map(ids.map((id, i) => [id, readStoredBlocks(results[i]?.data?.definitionJson)])),
    [ids],
  )
  const blocks = useQueries({
    queries: ids.map((id) => ({
      queryKey: queryKeys.workflow(id),
      queryFn: () => apiClient.workflows.get(id),
      retry: false,
    })),
    combine,
  })
  return useCallback((workflowId: string) => blocks.get(workflowId) ?? NO_BLOCKS, [blocks])
}
