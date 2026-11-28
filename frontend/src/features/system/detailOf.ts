import type { ZodType } from 'zod'
import type { SystemStatusBox } from '../../contracts/systemStatusContracts'

export function detailOf<T>(box: SystemStatusBox, schema: ZodType<T>): T | null {
  const parsed = schema.safeParse(box.detail)
  return parsed.success ? parsed.data : null
}
