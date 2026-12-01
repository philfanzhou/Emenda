const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const { chromium } = require('playwright-core');

test('selects from paged names, ignores obsolete responses and supports historical IDs', async t => {
  const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH });
  t.after(() => browser.close());
  const page = await browser.newPage();
  const picker = readFileSync(join(__dirname, '../../src/Host/Admin/Assets/student-picker.html'), 'utf8');
  await page.setContent(picker + `<script>
    window.selections = [];
    setupStudentPicker('', async url => {
      const query = new URL(url, 'http://fixture').searchParams;
      const q = query.get('q'), page = Number(query.get('page'));
      if (q === '旧') await new Promise(resolve => window.releaseOld = resolve);
      if (q === '故障') throw new Error('学生目录暂不可用');
      return {data:{items:[{id:'student-' + page, name:q, grade:3}], nextPage:page === 1 ? 2 : null}};
    }, id => selections.push(id));
  </script>`);
  const field = page.getByRole('searchbox');
  await field.fill('旧'); await page.waitForFunction(() => !!window.releaseOld);
  await field.fill('小明');
  await page.getByRole('button', {name:/小明 · 小学三年级 · student-1/}).waitFor();
  await page.evaluate(() => releaseOld());
  await page.getByRole('button', {name:'下一页学生'}).click();
  assert.deepEqual(await page.evaluate(() => selections), []);
  await page.getByRole('button', {name:/小明 · 小学三年级 · student-2/}).click();
  assert.deepEqual(await page.evaluate(() => selections), ['student-2']);
  await page.getByRole('button', {name:'清除'}).click();
  await field.fill('故障'); await page.getByText('学生目录暂不可用').waitFor();
  await page.getByRole('combobox').selectOption('id');
  await field.fill('legacy-student'); await field.press('Enter');
  assert.deepEqual(await page.evaluate(() => selections), ['student-2','','legacy-student']);
});
