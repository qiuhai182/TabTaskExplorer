// Connect to WebView2 remote debugging port and dump browser injection logs
const puppeteer = require('puppeteer-core');
const http = require('http');

async function waitForPort(timeoutMs = 30000, intervalMs = 1000) {
  const startTime = Date.now();
  while (Date.now() - startTime < timeoutMs) {
    try {
      const json = await new Promise((resolve, reject) => {
        http.get('http://localhost:9222/json/list', (res) => {
          let data = '';
          res.on('data', chunk => data += chunk);
          res.on('end', () => {
            try { resolve(JSON.parse(data)); } catch (e) { reject(e); }
          });
        }).on('error', reject);
      });
      if (json && json.length > 0) return json;
    } catch (e) { /* port not ready */ }
    await new Promise(r => setTimeout(r, intervalMs));
  }
  throw new Error('Timed out waiting for port 9222');
}

async function main() {
  console.log('Waiting for WebView2 debug port 9222...');
  let targets;
  try {
    targets = await waitForPort(60000);
  } catch (e) {
    console.error('Port not available:', e.message);
    process.exit(1);
  }

  console.log('Targets found:', targets.length);
  targets.forEach((t, i) => console.log(`  [${i}] ${t.url} - ${t.title}`));

  const pageTargets = targets.filter(t => t.type === 'page' && !t.url.startsWith('devtools://'));
  if (pageTargets.length === 0) {
    console.log('No page targets found. Open a browser tab in TabTaskExplorer first.');
    process.exit(1);
  }

  const target = pageTargets[0];
  console.log(`\nConnecting to: ${target.url} (${target.title})`);

  const browser = await puppeteer.connect({
    browserWSEndpoint: target.webSocketDebuggerUrl,
    defaultViewport: null,
  });

  const page = (await browser.pages())[0];
  console.log(`Page ready: ${page.url()}`);

  // Inject console listener
  const logs = [];
  page.on('console', async (msg) => {
    const text = msg.text();
    if (text.includes('[TTE]')) {
      logs.push({ type: msg.type(), text });
      console.log(`  [${msg.type()}] ${text}`);
    }
  });

  // Wait a bit for any pending logs
  await new Promise(r => setTimeout(r, 2000));

  // Trigger a re-apply by evaluating the apply script
  console.log('\n--- Re-applying theme to trigger logs ---');
  await page.evaluate(() => {
    if (window.__tteTheme) {
      console.log('[TTE-DEBUG] Manual re-apply start');
      window.__tteTheme.apply(window.__TTE_THEME__, true);
      console.log('[TTE-DEBUG] Manual re-apply done');
    } else {
      console.log('[TTE-DEBUG] __tteTheme not found!');
    }
  });

  await new Promise(r => setTimeout(r, 3000));

  // Check final DarkReader state
  console.log('\n--- Final state check ---');
  const finalState = await page.evaluate(() => {
    var dr = window.DarkReader ? {
      exists: true,
      isEnabled: window.DarkReader.isEnabled ? window.DarkReader.isEnabled() : 'unknown',
      hasSetFetch: typeof window.DarkReader.setFetchMethod === 'function',
    } : { exists: false };
    var drStyles = document.querySelectorAll('style[data-darkreader]').length;
    var bodyBg = document.body ? getComputedStyle(document.body).backgroundColor : 'no body';
    var htmlBg = getComputedStyle(document.documentElement).backgroundColor;
    return {
      darkreader: dr,
      darkreaderStyleCount: drStyles,
      bodyBackground: bodyBg,
      htmlBackground: htmlBg,
      tteTheme: window.__TTE_THEME__,
      tteState: window.__tteTheme ? window.__tteTheme.getState() : null,
    };
  });
  console.log(JSON.stringify(finalState, null, 2));

  // Take screenshot
  await page.screenshot({ path: 'D:\\TabTaskExplorer\\debug-screenshot.png', fullPage: false });
  console.log('\nScreenshot saved to debug-screenshot.png');

  await browser.disconnect();
}

main().catch(e => { console.error('FATAL:', e); process.exit(1); });
