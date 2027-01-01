import { createMockHost } from '../../../widget-sdk/frame/mockHost'
import { generateMockHistory, generateMockState } from './mockDataGenerator'

export const previewHost = createMockHost({ value: generateMockState, history: generateMockHistory })
