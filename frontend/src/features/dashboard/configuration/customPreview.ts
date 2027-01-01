import { createContext } from 'react'

export const CustomPreviewContext = createContext<readonly [boolean, (value: boolean) => void]>([false, () => {}])
