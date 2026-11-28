export interface UpdateReviewContext {
  moduleInstanceId: string
  pluginTypeId: string
  toVersion: string
}

export type OnReviewUpdate = (context: UpdateReviewContext) => void

export const noopReviewUpdate: OnReviewUpdate = () => {}
