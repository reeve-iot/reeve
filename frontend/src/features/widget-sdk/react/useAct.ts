import { useCallback } from 'react'
import { useMutation } from '@tanstack/react-query'
import type { Action, ResultOf } from '../contract/actions'
import { useWidgetHost } from './WidgetHostContext'

const keepInline = () => {}

export function useAct({ onError }: { onError: 'notify' | 'inline' }) {
  const host = useWidgetHost()
  const { mutate, isPending, error } = useMutation({
    mutationFn: (action: Action) => host.act<Action>(action),
    ...(onError === 'inline' ? { onError: keepInline } : {}),
  })
  const act = useCallback(
    <A extends Action>(action: A, options?: { onSuccess?: (result: ResultOf<A>) => void }) =>
      mutate(action, { onSuccess: (result) => options?.onSuccess?.(result as ResultOf<A>) }),
    [mutate],
  )
  return { act, isPending, error }
}
