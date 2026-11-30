// Run with node --test and playwright-core on Node's module search path.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const { chromium } = require('playwright-core');

const assets = join(__dirname, '../../src/Host/Admin/Assets');
const styles = readFileSync(join(assets, 'console.css'), 'utf8');
const viewer = readFileSync(join(assets, 'image-preview.html'), 'utf8');
const sheet = '<svg xmlns="http://www.w3.org/2000/svg" width="2000" height="3000"><rect width="100%" height="100%" fill="white"/></svg>';

test('original-size images keep their close control and return to the parent dialog', async t => {
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH });
  t.after(() => browser.close());
  for (const viewport of [{width:390, height:844}, {width:1366, height:900}]) {
    await t.test(`${viewport.width}px`, async () => {
      const page = await browser.newPage({ viewport });
      try {
        let failOriginal = true, failMedium = true;
        await page.route('http://fixture.test/**', route => {
          const original = route.request().url().endsWith('/original');
          if (original ? failOriginal : failMedium) {
            return route.fulfill({status:503, body:''});
          }
          return route.fulfill({contentType:'image/svg+xml', body:sheet});
        });
        await page.setContent(`<style>${styles}</style>
          <dialog id="detail"><button id="trigger">题图</button></dialog>${viewer}
          <script>
          document.getElementById('detail').showModal();
          document.getElementById('trigger').onclick = () => openImagePreview({
            fullscreenUrl:'http://fixture.test/medium', originalUrl:'http://fixture.test/original'
          }, '题图 1');
          </script>`);
        const trigger = page.locator('#trigger');
        const toggle = page.locator('#previewOriginal');
        await trigger.click();
        // An unavailable derivative must still allow switching to the original.
        await page.getByRole('button', {name:'重试'}).waitFor();
        failMedium = false;
        await toggle.click();
        await page.getByRole('button', {name:'重试'}).waitFor();
        failOriginal = false;
        await page.getByRole('button', {name:'重试'}).click();
        await page.locator('#previewPhoto:visible').waitFor();
        assert.equal(await page.locator('#previewPhoto').getAttribute('src'), 'http://fixture.test/original');
        const scrolled = await page.locator('.preview-stage').evaluate(stage => {
          stage.scrollTo(stage.scrollWidth, stage.scrollHeight);
          return stage.scrollTop > 0 && stage.scrollLeft > 0;
        });
        assert.ok(scrolled);
        // A real hit test at the scrolled position catches a toolbar pushed offscreen.
        await page.getByRole('button', {name:'关闭预览'}).click();
        assert.ok(await trigger.evaluate(b => b === document.activeElement && b.closest('dialog').open));
        await trigger.click();
        await page.getByRole('button', {name:'查看原图'}).click();
        await page.getByRole('button', {name:'适应窗口'}).click();
        await page.keyboard.press('Escape');
        await page.locator('#imagePreview').waitFor({state:'hidden'});
        assert.ok(await trigger.evaluate(b => b === document.activeElement && b.closest('dialog').open));
      } finally {
        await page.close();
      }
    });
  }
});
