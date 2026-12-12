// 開発時だけ使う一覧レポートのブラウザ検証。個別レポートは既存の検証ツールも使う。
import assert from 'node:assert/strict';
import { readFile, mkdir, access } from 'node:fs/promises';
import { createRequire } from 'node:module';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
const { chromium } = createRequire(import.meta.url)('playwright');
const filename = path.resolve(process.argv[2]);
const output = path.resolve(process.argv[3] ?? 'out/directory-browser');
const report = JSON.parse(await readFile(path.join(path.dirname(filename), 'index.json'), 'utf8'));
const noIssues = f => f.status === 'same' && f.warning_count === 0;
const files = [...report.files].sort((a, b) => Number(noIssues(a)) - Number(noIssues(b)));
await mkdir(output, { recursive: true });
const browser = await chromium.launch(process.env.REPORTDIFF_BROWSER ? { executablePath: process.env.REPORTDIFF_BROWSER } : { channel: 'chrome' });
const results = [], errors = [], external = [];

async function checkLayout(page) {
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  const overflow = await page.locator('.file, .path, dd, .error, .count, .result, li').evaluateAll(elements =>
    elements.filter(e => {
      const box = e.getBoundingClientRect();
      return box.width > 0 && (e.scrollWidth > e.clientWidth + 1 || box.x < 0 || box.right > innerWidth + 1);
    }).map(e => e.textContent));
  assert.deepEqual(overflow, []);
}

try {
  for (const width of [1280, 390]) {
    const context = await browser.newContext({ viewport: { width, height: 900 } });
    const page = await context.newPage();
    page.on('pageerror', e => errors.push(String(e)));
    page.on('request', r => { if (!r.url().startsWith('file:')) external.push(r.url()); });
    await page.goto(pathToFileURL(filename).href);
    assert.equal(await page.locator('article.file').count(), report.files.length);
    assert.equal(await page.locator('script').count(), 0);
    if (width === 1280) {
      const rows = await page.locator('article.file').evaluateAll(items => items.map(row => ({
        id: row.id, path: row.querySelector('h3').textContent, text: row.textContent,
        links: Array.from(row.querySelectorAll('a'), a => a.getAttribute('href'))
      })));
      for (const [i, file] of files.entries()) {
        assert.equal(rows[i].id, file.id);
        assert.equal(rows[i].path, file.relative_path);
        assert.deepEqual(rows[i].links, [file.html, file.json].filter(Boolean));
        if (!file.comparison) assert.match(rows[i].text, /未比較/);
      }
      for (const href of await page.locator('a').evaluateAll(links => links.map(a => a.getAttribute('href')))) {
        assert.doesNotMatch(href, /^(?:[a-z]+:|\/)/i);
        await access(path.resolve(path.dirname(filename), href));
      }
    }
    await page.keyboard.press('Tab');
    assert.equal(await page.evaluate(() => getComputedStyle(document.activeElement).outlineStyle), 'solid');
    const first = files.find(f => f.html);
    if (first) {
      assert.equal(await page.evaluate(() => document.activeElement.tagName), 'A');
      await page.keyboard.press('Enter');
      await page.waitForURL(pathToFileURL(path.join(path.dirname(filename), first.html)).href);
      await page.goBack();
    }
    if (report.ignored.length) {
      await page.locator('summary').focus(); await page.keyboard.press('Enter');
      assert.equal(await page.locator('details').getAttribute('open'), '');
    }
    assert.equal(await page.locator('details li').count(), report.ignored.length);
    await checkLayout(page);
    await page.evaluate(() => window.scrollTo(0, 0));
    await page.screenshot({ path: path.join(output, `directory-${width}.png`), fullPage: true });
    const failure = page.locator('.file').filter({ has: page.locator('p.error') }).first();
    if (await failure.count()) await failure.screenshot({ path: path.join(output, `directory-error-${width}.png`) });
    results.push({ width, files: report.files.length, overflow: false, keyboard: true, relative_links: true });
    await context.close();
  }
  // A4 縦、左右 13mm の余白を除いた本文幅を 96dpi に換算する。
  const width = Math.floor((210 - 2 * 13) * 96 / 25.4);
  const noJs = await browser.newContext({ javaScriptEnabled: false, viewport: { width, height: 1000 } });
  const page = await noJs.newPage(); await page.goto(pathToFileURL(filename).href);
  assert.equal(await page.locator('article.file').count(), report.files.length);
  await page.emulateMedia({ media: 'print' });
  await checkLayout(page);
  assert.equal(await page.locator('.links:visible, .configuration:visible').count(), 0);
  const printed = await page.locator('article.file:visible').allInnerTexts();
  assert.equal(printed.length, report.files.length);
  for (const [i, file] of files.entries()) {
    if (!file.comparison) assert.match(printed[i], /未比較/);
    if (file.error) assert.ok(printed[i].includes(file.error.code));
    if (file.comparison?.difference_count_complete === false) assert.match(printed[i], /検出分のみ/);
    if (file.comparison?.aggregated_difference_count != null) assert.match(printed[i], /集約後.*ページ別内訳/);
  }
  await page.pdf({ path: path.join(output, 'directory.pdf'), preferCSSPageSize: true });
  await noJs.close();
  assert.deepEqual(errors, []); assert.deepEqual(external, []);
  console.log(JSON.stringify({ browser: browser.version(), results, errors, external_requests: external, no_javascript: true, print_rows: printed.length }, null, 2));
} finally { await browser.close(); }
