const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');

const ROOT = path.resolve(__dirname, '..');
const LOGO = path.join(ROOT, 'logo');
const PNG = path.join(LOGO, 'png');
const SOCIAL = path.join(ROOT, 'social');
fs.mkdirSync(PNG, { recursive: true });

const FONTS = 'https://fonts.googleapis.com/css2?family=Spectral:wght@500;600;700&family=Inter:wght@400;500;600&family=JetBrains+Mono:wght@400;500&display=swap';

async function renderSvg(browser, svgFile, outFile, widthPx, { withFonts = false } = {}) {
  const svg = fs.readFileSync(path.join(LOGO, svgFile), 'utf8');
  const page = await browser.newPage({ deviceScaleFactor: 1 });
  const fontLinks = withFonts
    ? `<link rel="preconnect" href="https://fonts.gstatic.com" crossorigin><link href="${FONTS}" rel="stylesheet">`
    : '';
  await page.setContent(
    `<!DOCTYPE html><html><head><meta charset="utf-8">${fontLinks}
     <style>*{margin:0;padding:0}html,body{background:transparent}
     #wrap{display:inline-block}#wrap svg{display:block;width:${widthPx}px;height:auto}</style></head>
     <body><div id="wrap">${svg}</div></body></html>`,
    { waitUntil: 'networkidle' }
  );
  if (withFonts) { try { await page.evaluate(() => document.fonts.ready); } catch (e) {} }
  await page.waitForTimeout(150);
  const el = await page.$('#wrap');
  await el.screenshot({ path: path.join(PNG, outFile), omitBackground: true });
  await page.close();
  console.log('  svg→png:', outFile, `(${widthPx}px wide)`);
}

async function renderHtml(browser, htmlFile, outFile, w, h) {
  const page = await browser.newPage({ viewport: { width: w, height: h }, deviceScaleFactor: 1 });
  await page.goto('file://' + path.join(SOCIAL, htmlFile), { waitUntil: 'networkidle' });
  try { await page.evaluate(() => document.fonts.ready); } catch (e) {}
  await page.waitForTimeout(250);
  await page.screenshot({ path: path.join(SOCIAL, outFile), clip: { x: 0, y: 0, width: w, height: h } });
  await page.close();
  console.log('  html→png:', outFile, `(${w}x${h})`);
}

(async () => {
  const browser = await chromium.launch();
  console.log('Rendering Reeve raster assets…');

  await renderHtml(browser, 'og-image.html', 'og-image.png', 1200, 630);

  await renderSvg(browser, 'reeve-mark.svg', 'reeve-mark-1024.png', 1024);
  await renderSvg(browser, 'reeve-mark.svg', 'reeve-mark-512.png', 512);
  await renderSvg(browser, 'reeve-mark.svg', 'reeve-mark-256.png', 256);
  await renderSvg(browser, 'reeve-mark-on-dark.svg', 'reeve-mark-on-dark-1024.png', 1024);
  await renderSvg(browser, 'reeve-mark-mono.svg', 'reeve-mark-mono-512.png', 512);

  await renderSvg(browser, 'reeve-wordmark.svg', 'reeve-wordmark-1024.png', 1024, { withFonts: true });

  await renderSvg(browser, 'reeve-favicon.svg', 'reeve-favicon-512.png', 512);
  await renderSvg(browser, 'reeve-favicon.svg', 'reeve-favicon-180.png', 180);
  await renderSvg(browser, 'reeve-favicon.svg', 'reeve-favicon-32.png', 32);
  await renderSvg(browser, 'reeve-favicon.svg', 'reeve-favicon-16.png', 16);

  await renderSvg(browser, 'reeve-clearspace.svg', 'reeve-clearspace-1600.png', 1600, { withFonts: true });

  await browser.close();
  console.log('Done.');
})().catch(e => { console.error('RENDER FAILED:', e); process.exit(1); });
