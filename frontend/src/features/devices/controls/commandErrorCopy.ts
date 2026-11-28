import { createContext, useContext, useMemo } from 'react'

import type { ResidentFacingErrorCopy } from '../../../lib/queryClient'

export const CommandErrorCopyContext = createContext<ResidentFacingErrorCopy | undefined>(undefined)

export function useCommandErrorMeta(): { residentFacingError: ResidentFacingErrorCopy } | undefined {
  const copy = useContext(CommandErrorCopyContext)
  return useMemo(() => (copy === undefined ? undefined : { residentFacingError: copy }), [copy])
}
