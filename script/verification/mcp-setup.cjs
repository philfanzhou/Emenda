const { test } = require('node:test');
const assert = require('node:assert/strict');
const { join } = require('node:path');
const { chromium } = require('playwright-core');

test('setup copies only the public origin and works without clipboard access', async t => {
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH });
  t.after(() => browser.close());
  const page = await browser.newPage();
  await page.route('**/*', route => route.fulfill({
    path: join(__dirname, '../../src/Host/Mcp/Setup.html'), contentType: 'text/html; charset=utf-8'
  }));
  // Keep the test out of the user's clipboard.
  await page.addInitScript(() => Object.defineProperty(navigator, 'clipboard', {
    value: { writeText: async text => {
      if (window.denied) throw new Error('denied');
      window.copied = text;
    } }
  }));
  await page.goto('https://mcp.example.test:8443/setup?private=yes#secret');
  const button = page.getByRole('button', {name:'复制这句话'});
  await button.click();
  const message = await page.evaluate(() => window.copied);
  assert.match(message, /https:\/\/mcp\.example\.test:8443\/setup /);
  assert.doesNotMatch(message, /private|secret|Bearer|EMENDA_KEY/);
  assert.equal(message, await page.locator('#prompt').textContent());
  await page.setViewportSize({ width: 320, height: 700 });
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 320);
  await page.evaluate(() => { window.denied = true; });
  await button.click();
  assert.equal(await page.evaluate(() => getSelection().toString()), message);
  await page.goto('http://mcp.example.test/setup');
  assert.equal(await page.locator('#copy').isVisible(), false);
  await page.goto('https://user:private@mcp.example.test/setup');
  // Chromium may strip credentials before the page sees the URL.
  assert.doesNotMatch(await page.locator('#prompt').textContent(), /user|private/);
  if (await button.isVisible()) {
    await button.click();
    assert.equal(await page.evaluate(() => window.copied), message.replace(':8443', ''));
  }
  await page.goto('http://127.0.0.1:5007/setup');
  await button.click();
  assert.match(await page.evaluate(() => window.copied), /http:\/\/127\.0\.0\.1:5007\/setup /);
});
