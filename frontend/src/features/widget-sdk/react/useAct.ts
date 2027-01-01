import { useCallback } from 'react'
import { useMutation } from '@tanstack/react-query'
import type { Action, ResultOf } from '../contract/actions'
import { useWidgetHost } from './WidgetHostContext'

const keepInline = () => {}

export function useAct({ onError }: { onError: 'notify' | 'inline' }) {
  const host = useWidgetHost()
  const { mutateAsync, isPending, error } = useMutation({
    mutationFn: (action: Action) => host.act<Action>(action),
    ...(onError === 'inline' ? { onError: keepInline } : {}),
  })
  const act = useCallback(
    <A extends Action>(action: A, options?: { onSuccess?: (result: ResultOf<A>) => void }) => {
      void mutateAsync(action).then(
        (result) => options?.onSuccess?.(result as ResultOf<A>),
        () => {},
      )
    },
    [mutateAsync],
  )
  return { act, isPending, error }
}
