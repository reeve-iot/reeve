import type { WidgetSdkCompatibility } from '../contracts/generated/dashboards'

export const TOO_OLD_MESSAGE =
  "Widget 'Energy Flow' needs Reeve SDK 2.5.0 or newer in the 2.x line; this Reeve provides SDK 2.0.0. Upgrade Reeve to a release that provides SDK 2.5.0."

export const tooOld: WidgetSdkCompatibility = {
  compatible: false,
  reason: 'sdk_too_old',
  requiredSdkVersion: '2.5.0',
  providedSdkVersion: '2.0.0',
  message: TOO_OLD_MESSAGE,
}

export const admittedInWarnMode: WidgetSdkCompatibility = { ...tooOld, compatible: true }
