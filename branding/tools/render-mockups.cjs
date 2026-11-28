const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');

const ROOT = path.resolve(__dirname, '..');
const MOCK = path.join(ROOT, 'mockups');
const OUT = path.join(MOCK, 'png');
const TMP = path.join(MOCK, '.render');
fs.mkdirSync(OUT, { recursive: true });
fs.mkdirSync(TMP, { recursive: true });

const V = (o) => Object.entries(o).map(([k, val]) => `  --${k}:${val};`).join('\n');

const PALETTES = {
  'heritage': V({
    bg:'#F8F4ED', surface:'#FFFFFF', 'surface-2':'#F1EADC', border:'#E5DCCB',
    text:'#22302A', 'text-dim':'#6E7D74', primary:'#1B4332', 'primary-ink':'#F8F4ED',
    accent:'#C9A267', cta:'#1B4332', 'cta-ink':'#F8F4ED', ok:'#3F7D5A', warn:'#B8862F', danger:'#B4533E',
    'sidebar-bg':'#1B4332', 'sidebar-ink':'#F8F4ED',
  }),
  'slate-brass': V({
    bg:'#F5F6F8', surface:'#FFFFFF', 'surface-2':'#EEF1F4', border:'#DCE1E7',
    text:'#1E2A33', 'text-dim':'#6A7682', primary:'#334155', 'primary-ink':'#F5F7FA',
    accent:'#C9A267', cta:'#334155', 'cta-ink':'#F5F7FA', ok:'#3F7D5A', warn:'#B8862F', danger:'#B4533E',
    'sidebar-bg':'#334155', 'sidebar-ink':'#F5F7FA',
  }),
  'forest-terracotta': V({
    bg:'#F8F4ED', surface:'#FFFFFF', 'surface-2':'#F1EADC', border:'#E5DCCB',
    text:'#22302A', 'text-dim':'#6E7D74', primary:'#1B4332', 'primary-ink':'#F8F4ED',
    accent:'#C56A45', cta:'#1B4332', 'cta-ink':'#F8F4ED', ok:'#3F7D5A', warn:'#C58A2E', danger:'#9E3B33',
    'sidebar-bg':'#1B4332', 'sidebar-ink':'#F8F4ED',
  }),
  'heritage-dark': V({
    bg:'#0F1714', surface:'#172420', 'surface-2':'#1F2E28', border:'#2C3D36',
    text:'#EDEAE1', 'text-dim':'#9DB0A6', primary:'#7FB89A', 'primary-ink':'#0F1714',
    accent:'#D2A969', cta:'#D2A969', 'cta-ink':'#13201A', ok:'#5FB089', warn:'#D9B97E', danger:'#D9755C',
    'sidebar-bg':'#0C140F', 'sidebar-ink':'#E7EFE8',
  }),
};

const PAGES = ['dashboard', 'workflow'];
const RE = /(\/\* PALETTE:START \*\/)[\s\S]*?(\/\* PALETTE:END \*\/)/;

(async () => {
  const browser = await chromium.launch();
  console.log('Rendering mockup palette variants…');
  for (const page of PAGES) {
    const src = fs.readFileSync(path.join(MOCK, `${page}.html`), 'utf8');
    if (!RE.test(src)) { console.error(`  !! no PALETTE markers in ${page}.html`); continue; }
    for (const [name, vars] of Object.entries(PALETTES)) {
      const swapped = src.replace(RE, `$1\n${vars}\n$2`);
      const tmpFile = path.join(TMP, `${page}-${name}.html`);
      fs.writeFileSync(tmpFile, swapped);
      const p = await browser.newPage({ viewport: { width: 1440, height: 960 }, deviceScaleFactor: 1 });
      await p.goto('file://' + tmpFile, { waitUntil: 'networkidle' });
      try { await p.evaluate(() => document.fonts.ready); } catch (e) {}
      await p.waitForTimeout(250);
      const outFile = path.join(OUT, `${page}-${name}.png`);
      await p.screenshot({ path: outFile, fullPage: true });
      await p.close();
      console.log(`  ${page} · ${name} → png/${page}-${name}.png`);
    }
  }
  await browser.close();
  console.log('Done.');
})().catch(e => { console.error('RENDER FAILED:', e); process.exit(1); });
