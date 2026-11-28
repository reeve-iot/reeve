import { useState } from 'react'

import WorkloadDeploymentPage from './WorkloadDeploymentPage'
import type { UpdateReviewContext } from './updateReviewSeam'
import WorkloadUpdateFlowDialog from '../update/WorkloadUpdateFlowDialog'

export default function WorkloadDeploymentRoute() {
  const [review, setReview] = useState<UpdateReviewContext | null>(null)

  return (
    <>
      <WorkloadDeploymentPage onReviewUpdate={setReview} />
      {review ? (
        <WorkloadUpdateFlowDialog
          moduleInstanceId={review.moduleInstanceId}
          pluginTypeId={review.pluginTypeId}
          toVersion={review.toVersion}
          open
          onClose={() => setReview(null)}
        />
      ) : null}
    </>
  )
}
