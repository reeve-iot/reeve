import { skipToken, useQuery, type UseQueryOptions } from '@tanstack/react-query'
import { useMemo } from 'react'
import { useAuthStore } from '../../auth/authStore'
import type { AnswerOf, Question } from '../contract/questions'
import { asking, viewerOf, type Source } from '../host/questions'

const NOT_ASKED: UseQueryOptions<unknown> = { queryKey: ['widget-question'], queryFn: skipToken }

export function useQuestion<Q extends Question>(question: Q | null, { refreshMs }: { refreshMs?: number } = {}) {
  const user = useAuthStore((state) => state.user)
  const viewer = useMemo(() => viewerOf(user), [user])
  const asked = question === null ? null : asking(question, viewer)
  const needed = useQuery<unknown>(source(asked?.needs))
  const names = useQuery<unknown>(source(asked?.names))
  const read = asked?.main(needed.data)
  const main = useQuery<unknown, Error, AnswerOf<Q> | undefined>(
    asked && read
      ? {
          ...read,
          refetchInterval: refreshMs ?? read.refetchInterval,
          select: (data) => asked.answer(data, names.data),
        }
      : { queryKey: NOT_ASKED.queryKey, queryFn: skipToken },
  )
  return { data: main.data, isLoading: main.isLoading, failed: main.isError }
}

function source(options: Source | null | undefined): UseQueryOptions<unknown> {
  return options ?? NOT_ASKED
}
