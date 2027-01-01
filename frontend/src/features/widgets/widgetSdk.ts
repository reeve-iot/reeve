import type { WidgetSdkCompatibility } from '../../contracts/generated/dashboards'
import { ANOMALY_CODE_LABELS } from '../admin/pluginAnomalyLabels'

export interface WidgetSdkRefusal {
  label: string
  message: string
}

const WIDGET_REASON_LABELS: Record<string, string> = {
  ...ANOMALY_CODE_LABELS,
  invalid_manifest: 'Invalid widget manifest',
}

export function widgetSdkRefusal(verdict: WidgetSdkCompatibility | null | undefined): WidgetSdkRefusal | null {
  if (!verdict || verdict.compatible) return null
  const label = (verdict.reason && WIDGET_REASON_LABELS[verdict.reason]) || 'Not compatible with this Reeve'
  return { label, message: verdict.message ?? label }
}
