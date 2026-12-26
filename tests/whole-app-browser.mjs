// Opens every page of a running throwaway DVR at desktop and narrow widths; started by whole-app-live.py.
import {createRequire} from 'node:module';
import {readFileSync} from 'node:fs';
import {join} from 'node:path';
const require = createRequire(import.meta.url);
const {origin, username, password, shots, secret, upstream, only} = JSON.parse(readFileSync(0, 'utf8'));
const {chromium} = require(process.env.PLAYWRIGHT_MODULE);
const browser = await chromium.launch({headless: true, executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH});
const problems = [], jargon = /\b(ingests?|loopback|metadata|quota|operator|epoch|lease|actor|payload|xmltv|capability|credentials?|uncertain|unverified|compatibility|GiB|MiB|NaN|undefined|null)\b|\[object/i;
try {
  const context = await browser.newContext({viewport: {width: 1280, height: 900}, locale: 'en-CA', timezoneId: 'America/Toronto'});
  const watched = async name => {
    const page = await context.newPage();
    page.where = name;
    watch(page);
    return page;
  };
  const watch = page => {
  page.on('pageerror', error => problems.push(`${page.where}: ${error.message}`));
  page.on('console', line => { if (line.type() === 'error' && !/401|403|503/.test(line.text())) problems.push(`${page.where}: console ${line.text()}`); });
  page.on('response', reply => { if (reply.status() >= 500 && !reply.url().includes('sonarr')) problems.push(`${page.where}: ${reply.status()} ${new URL(reply.url()).pathname}`); });
  page.on('dialog', dialog => dialog.accept());
  };
  context.setDefaultTimeout(8000);
  const page = await watched('login');
  await page.goto(origin);
  await page.locator('input[name=username]').fill(username);
  await page.locator('input[name=password]').fill(password);
  await page.locator('form button').first().click();
  await page.locator('#dvr-main').waitFor({timeout: 15000});
  const check = async (page, name) => {
    await page.waitForTimeout(1200);
    for (const summary of await page.locator('#dvr-main details:not([open]) > summary').all()) await summary.click({timeout: 1500}).catch(() => {});
    await page.waitForTimeout(700);
    const seen = await page.locator('body').innerText();
    if (seen.includes(secret) || seen.includes(upstream)) problems.push(`${name}: shows a provider address`);
    const word = seen.split('\n').filter(line => jargon.test(line));
    if (word.length) problems.push(`${name}: wording: ${word.slice(0, 6).join(' | ')}`);
    if (await page.evaluate(() => document.documentElement.scrollWidth > innerWidth + 1)) problems.push(`${name}: wider than the window`);
    await page.screenshot({path: join(shots, name + '.png'), fullPage: true});
  };
  const visits = (only ? [] : [1280, 390]).flatMap(width => ['home', 'guide', 'find', 'recordings', 'upcoming', 'channels', 'settings', 'health'].map(path => ({width, path})));
  await Promise.all([0, 1, 2, 3].map(async () => {
    for (let visit; (visit = visits.shift());) {
      const tab = await watched(`${visit.path}-${visit.width}`);
      await tab.setViewportSize({width: visit.width, height: 900});
      await tab.goto(`${origin}/${visit.path}`);
      await tab.locator('#dvr-main').waitFor();
      await check(tab, tab.where);
      await tab.close();
    }
  }));
  if (!only) {
  // Take a station off the Plex list, put it back, then add one by hand.
  page.where = 'plex-list';
  await page.goto(`${origin}/channels`);
  await page.getByText('Top Canadian stations').click();
  await page.getByRole('button', {name: /^Remove .*CBC.* from Plex$/}).click();
  await page.getByText('Removed by you (1)').click();
  await page.getByRole('button', {name: /^Put .*CBC.* back$/}).click();
  await page.getByText('Removed by you').waitFor({state: 'detached'});
  await page.getByPlaceholder('Station name').fill('Justice');
  await page.getByRole('button', {name: /Remove from Plex|Add to Plex/}).first().waitFor();
  await page.screenshot({path: join(shots, 'plex-list.png'), fullPage: true});
  }
  // Book a show the way a person does: search, pick a broadcast, record it, then cancel it.
  page.where = 'book';
  await page.goto(`${origin}/find?search=EastEnders`);
  await page.locator('.find-result').first().click();
  await page.locator('.find-airing').getByRole('button', {name: /^Record/}).last().click();
  await page.getByText('● Booked').first().waitFor();
  await page.screenshot({path: join(shots, 'book-1.png'), fullPage: true});
  await page.locator('.find-airing-open').last().click();
  await page.getByText('Channel version and extra time').waitFor();
  await page.screenshot({path: join(shots, 'book-2.png'), fullPage: true});
  await page.goto(`${origin}/upcoming`);
  await page.getByText('EastEnders').first().waitFor();
  for (const summary of await page.locator('#dvr-main article details:not([open]) > summary').all()) await summary.click().catch(() => {});
  await page.screenshot({path: join(shots, 'book-3.png'), fullPage: true});
  await page.getByRole('button', {name: 'Cancel recording'}).first().click();
  await page.getByText('No upcoming recordings.').waitFor();
} catch (error) { problems.push('stopped: ' + error.message.slice(0, 600)); }
finally { await browser.close(); }
console.log(JSON.stringify({problems}, null, 1));
process.exitCode = problems.length ? 1 : 0;
