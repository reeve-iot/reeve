export interface BrandTokens {
  bg: string; surface: string; surface2: string; border: string
  text: string; textDim: string; textDisabled: string
  primary: string; primaryInk: string
  accent: string; cta: string; ctaInk: string
  sidebarBg: string; sidebarInk: string
  ok: string; warn: string; danger: string
  warnText: string
  dangerText: string; okText: string
  okInk: string; warnInk: string; dangerInk: string; infoInk: string
  okHover: string; warnHover: string; dangerHover: string; infoHover: string
  primary50: string; primary200: string
  ok50: string; ok200: string
  warn50: string; warn200: string
  dgr50: string; dgr200: string
  infoMain: string; info50: string; info200: string
  grey50: string; grey100: string; grey200: string; grey300: string; grey400: string
}

export const tokens: { light: BrandTokens; dark: BrandTokens } = {
  light: {
    bg: '#F8F4ED', surface: '#FFFFFF', surface2: '#F1EADC', border: '#E5DCCB',
    text: '#22302A', textDim: '#5C6A61', textDisabled: '#9AA8A0',
    primary: '#1B4332', primaryInk: '#F8F4ED',
    accent: '#C9A267', cta: '#1B4332', ctaInk: '#F8F4ED',
    sidebarBg: '#1B4332', sidebarInk: '#F8F4ED',
    ok: '#3F7D5A', warn: '#B8862F', danger: '#B4533E', warnText: '#80601F',
    dangerText: '#A24B38', okText: '#397051',
    okInk: '#FFFFFF', warnInk: '#1A241E', dangerInk: '#FFFFFF', infoInk: '#FFFFFF',
    okHover: '#356A4C', warnHover: '#C2984E', dangerHover: '#994634', infoHover: '#3C4859',
    primary50: '#E7EDE9', primary200: '#A9C2B5',
    ok50: '#E8F1EC', ok200: '#AFCFBE',
    warn50: '#F7EFE1', warn200: '#E3C893',
    dgr50: '#F6E8E4', dgr200: '#E0B3A8',
    infoMain: '#475569', info50: '#EBEDF0', info200: '#B9C0CA',
    grey50: '#F1EADC', grey100: '#F1EADC', grey200: '#E5DCCB', grey300: '#E5DCCB', grey400: '#6E7D74',
  },
  dark: {
    bg: '#0F1714', surface: '#172420', surface2: '#1F2E28', border: '#2C3D36',
    text: '#EDEAE1', textDim: '#9DB0A6', textDisabled: '#6E7D74',
    primary: '#7FB89A', primaryInk: '#0F1714',
    accent: '#D2A969', cta: '#D2A969', ctaInk: '#13201A',
    sidebarBg: '#0C140F', sidebarInk: '#E7EFE8',
    ok: '#5FB089', warn: '#D9B97E', danger: '#D9755C', warnText: '#D9B97E',
    dangerText: '#DD7C64', okText: '#5FB089',
    okInk: '#0F1714', warnInk: '#0F1714', dangerInk: '#0F1714', infoInk: '#0F1714',
    okHover: '#559E7B', warnHover: '#C3A671', dangerHover: '#C76B54', infoHover: '#8592A5',
    primary50: '#1B2A24', primary200: '#2E4A3D',
    ok50: '#16271F', ok200: '#2C4A3A',
    warn50: '#2A2418', warn200: '#4A3F26',
    dgr50: '#2A1A15', dgr200: '#4A2A22',
    infoMain: '#94A3B8', info50: '#1B2630', info200: '#2E3E4A',
    grey50: '#1F2E28', grey100: '#1F2E28', grey200: '#2C3D36', grey300: '#2C3D36', grey400: '#9DB0A6',
  },
}
