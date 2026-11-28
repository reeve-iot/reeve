import { createTheme, type Theme } from '@mui/material/styles'
import { tokens, type BrandTokens } from './brandTokens'
import { radiusPx, reeveTokens, type ReeveTokens } from './designTokens'

declare module '@mui/material/styles' {
  interface PaletteColor { 50?: string; 200?: string; hover?: string }
  interface SimplePaletteColorOptions { 50?: string; 200?: string; hover?: string }
  interface Palette { surface: { inset: string }; warningText: { main: string }; errorText: { main: string }; successText: { main: string } }
  interface PaletteOptions { surface?: { inset: string }; warningText?: { main: string }; errorText?: { main: string }; successText?: { main: string } }
  interface Theme { reeve: ReeveTokens }
  interface ThemeOptions { reeve?: ReeveTokens }
  interface CssThemeVariables { enabled: true }
}

const HOVER_COLORS = ['info', 'success', 'warning', 'error'] as const
type HoverColor = (typeof HOVER_COLORS)[number]
const hoverColor = (c: unknown): HoverColor | undefined => HOVER_COLORS.find((h) => h === c)

function paletteFor(t: BrandTokens, mode: 'light' | 'dark') {
  return {
    mode,
    primary:   { main: t.primary, contrastText: t.primaryInk, 50: t.primary50, 200: t.primary200 },
    secondary: { main: t.accent, contrastText: t.sidebarBg },
    background: { default: t.bg, paper: t.surface },
    surface: { inset: t.surface2 },
    text:      { primary: t.text, secondary: t.textDim, disabled: t.textDisabled },
    divider:   t.border,
    info:    { main: t.infoMain, contrastText: t.infoInk,   hover: t.infoHover, 50: t.info50, 200: t.info200 },
    success: { main: t.ok,     contrastText: t.okInk,     hover: t.okHover,     50: t.ok50,   200: t.ok200 },
    warning: { main: t.warn,   contrastText: t.warnInk,   hover: t.warnHover,   50: t.warn50, 200: t.warn200 },
    warningText: { main: t.warnText },
    errorText:   { main: t.dangerText },
    successText: { main: t.okText },
    error:   { main: t.danger, contrastText: t.dangerInk, hover: t.dangerHover, 50: t.dgr50,  200: t.dgr200 },
    Alert: {
      successFilledBg: t.ok,       successFilledColor: t.okInk,
      warningFilledBg: t.warn,     warningFilledColor: t.warnInk,
      errorFilledBg:   t.danger,   errorFilledColor:   t.dangerInk,
      ...(mode === 'dark' && { infoStandardBg: t.info50, successStandardBg: t.ok50, warningStandardBg: t.warn50, errorStandardBg: t.dgr50 }),
    },
    ...(mode === 'dark' && { action: { active: t.text } }),
    grey: { 50: t.grey50, 100: t.grey100, 200: t.grey200, 300: t.grey300, 400: t.grey400 },
  }
}

export const alertRing = (theme: Theme, severity: 'info' | 'success' | 'warning' | 'error') =>
  `rgba(${theme.vars.palette[severity].mainChannel} / ${String(theme.reeve.tint.panelBorder)})`

export const theme = createTheme({
  cssVariables: { colorSchemeSelector: 'data-theme' },
  defaultColorScheme: 'light',
  colorSchemes: {
    light: { palette: paletteFor(tokens.light, 'light') },
    dark:  { palette: paletteFor(tokens.dark,  'dark')  },
  },
  reeve: reeveTokens,
  shape: { borderRadius: radiusPx.surface },
  typography: {
    fontFamily: '"Inter Variable", "Inter", system-ui, -apple-system, "Segoe UI", Roboto, Helvetica, Arial, sans-serif',
    h1: { fontFamily: '"Spectral", "Iowan Old Style", "Palatino Linotype", Georgia, serif', fontWeight: 600, fontSize: '2.4375rem', lineHeight: '3rem', letterSpacing: '-0.02em' },
    h2: { fontFamily: '"Spectral", "Iowan Old Style", "Palatino Linotype", Georgia, serif', fontWeight: 600, fontSize: '1.9375rem', lineHeight: '2.5rem', letterSpacing: '-0.01em' },
    h3: { fontFamily: '"Spectral", "Iowan Old Style", "Palatino Linotype", Georgia, serif', fontWeight: 500, fontSize: '1.5625rem', lineHeight: '2rem' },
    h4: { fontWeight: 600, fontSize: '1.25rem', lineHeight: '1.75rem' },
    h5: { fontWeight: 600 },
    h6: { fontWeight: 600 },
    button: { textTransform: 'none', fontWeight: 600 },
  },
  components: {
    MuiCard: {
      styleOverrides: {
        root: ({ theme }) => ({
          backgroundImage: 'none',
          boxShadow: '0 1px 4px rgba(0,0,0,0.06), 0 4px 16px rgba(0,0,0,0.04)',
          ...theme.applyStyles('dark', { boxShadow: '0 1px 4px rgba(0,0,0,0.4), 0 4px 16px rgba(0,0,0,0.3)' }),
        }),
      },
    },
    MuiPaper: { styleOverrides: { root: { backgroundImage: 'none' } } },
    MuiAlert: {
      styleOverrides: {
        standard: ({ theme, ownerState }) => theme.applyStyles('dark', { boxShadow: `inset 0 0 0 1px ${alertRing(theme, ownerState.severity ?? 'success')}` }),
      },
    },
    MuiButton: {
      styleOverrides: {
        root: { borderRadius: radiusPx.control, padding: '8px 20px' },
        contained: ({ theme, ownerState }) => ({
          boxShadow: 'none',
          '&:hover': { boxShadow: `0 2px 8px rgba(${theme.vars.palette.primary.mainChannel} / 0.3)` },
          ...(hoverColor(ownerState.color) && {
            '@media (hover: hover)': {
              '&:hover': { '--variant-containedBg': theme.vars.palette[hoverColor(ownerState.color)!].hover },
            },
          }),
          ...(ownerState.color === 'primary' &&
            theme.applyStyles('dark', {
              backgroundColor: theme.vars.palette.secondary.main,
              color: theme.vars.palette.secondary.contrastText,
              '&:hover': { backgroundColor: theme.vars.palette.secondary.dark },
            })),
        }),
      },
    },
    MuiDrawer: {
      styleOverrides: {
        paper: ({ theme }) => ({
          backgroundColor: theme.vars.palette.background.paper,
          borderRight: `1px solid ${theme.vars.palette.divider}`,
        }),
      },
    },
    MuiSnackbar: {
      styleOverrides: {
        root: ({ theme, ownerState }) => ({
          ...(ownerState.anchorOrigin?.vertical !== 'top' && {
            [theme.breakpoints.down('sm')]: { bottom: 'calc(8px + var(--reeve-bottom-nav-height, 0px))' },
          }),
        }),
      },
    },
    MuiTablePagination: {
      styleOverrides: {
        toolbar: ({ theme }) => ({
          flexWrap: 'wrap',
          justifyContent: 'flex-end',
          [theme.breakpoints.down('sm')]: { paddingLeft: theme.spacing(1), paddingRight: theme.spacing(1), rowGap: theme.spacing(0.5) },
        }),
        spacer: ({ theme }) => ({ [theme.breakpoints.down('sm')]: { display: 'none' } }),
        input: ({ theme }) => ({ [theme.breakpoints.down('sm')]: { marginRight: theme.spacing(1) } }),
        actions: ({ theme }) => ({ [theme.breakpoints.down('sm')]: { marginLeft: 0 } }),
      },
    },
    MuiTextField: { defaultProps: { variant: 'outlined', size: 'small' } },
    MuiChip: {
      styleOverrides: {
        root: ({ theme, ownerState }) => ({
          borderRadius: radiusPx.chip,
          ...(ownerState.variant === 'filled' && hoverColor(ownerState.color) && {
            ...(ownerState.clickable && { '&:hover': { backgroundColor: theme.vars.palette[hoverColor(ownerState.color)!].hover } }),
            ...((ownerState.clickable || ownerState.onDelete) && {
              '&.Mui-focusVisible': { backgroundColor: theme.vars.palette[hoverColor(ownerState.color)!].hover },
            }),
          }),
        }),
      },
    },
    MuiListItemButton: {
      styleOverrides: {
        root: ({ theme }) => ({
          borderRadius: radiusPx.control,
          margin: '2px 8px',
          '&.Mui-selected': {
            backgroundColor: `rgba(${theme.vars.palette.primary.mainChannel} / 0.12)`,
            '&:hover': { backgroundColor: `rgba(${theme.vars.palette.primary.mainChannel} / 0.18)` },
          },
        }),
      },
    },
    MuiCssBaseline: {
      styleOverrides: (theme) => ({
        html: { scrollBehavior: 'smooth' },
        body: { minWidth: 320 },
        '#root': { minHeight: '100vh' },
        '.leaflet-container': theme.applyStyles('dark', { backgroundColor: theme.vars.palette.surface.inset }),
      }),
    },
  },
})
