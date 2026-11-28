import { Fragment, type ReactNode } from 'react'
import { useParams } from 'react-router-dom'

export function RemountByParam({ param, children }: { param: string; children: ReactNode }) {
  const value = useParams()[param]
  return <Fragment key={value ?? '\0__no-param__'}>{children}</Fragment>
}
