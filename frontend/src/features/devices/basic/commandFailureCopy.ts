import type { ResidentFacingErrorCopy } from '../../../lib/queryClient'

export const COMMAND_FAILURE_COPY: ResidentFacingErrorCopy = {
  title: 'Command failed',
  message: 'The command could not be sent. Please try again.',
  byStatus: {
    401: 'Your session has expired. Please sign in again.',
    403: 'You do not have permission to control this device.',
    404: 'This device could not be found.',
    408: 'The device is not responding. Try again in a moment.',
    409: 'The device is busy right now. Try again in a moment.',
    503: 'The device is temporarily unavailable. Try again in a moment.',
    504: 'The device is not responding. Try again in a moment.',
  },
  byErrorCode: {
    'device.command.failed': 'The command was not carried out. Check the device and try again.',
  },
}
