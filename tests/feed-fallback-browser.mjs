import assert from 'node:assert/strict';
import {createRequire} from 'node:module';

const require = createRequire(import.meta.url);
const {chromium} = require(process.env.PLAYWRIGHT_MODULE);
let input = '';
for await (const chunk of process.stdin) input += chunk;
const {origin, recording, password, timeline} = JSON.parse(input);
assert.equal(new URL(origin).hostname, '127.0.0.1');

const browser = await chromium.launch({headless: true, executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH});
try {
  const context = await browser.newContext();
  await context.route('**/*', route => new URL(route.request().url()).origin === origin ? route.continue() : route.abort());
  const csrf = await (await context.request.get(origin + '/api/v1/csrf')).json();
  const login = await context.request.post(origin + '/api/v1/session', {
    data: {username: 'fallback-test', password}, headers: {Origin: origin, 'X-DVR-CSRF': csrf.csrfToken}
  });
  assert.ok(login.ok(), 'fixture session');
  const page = await context.newPage();
  await page.goto(origin + '/recordings/' + recording + '/watch');
  const video = page.locator('video');
  const button = page.getByRole('button', {name: /^Feed switch/});
  const seek = page.getByRole('slider', {name: 'Recording position'});

  const checkPosition = async (width, seconds, clock) => {
    try {
      await page.waitForFunction(([width, seconds, clock]) => {
        const video = document.querySelector('video');
        const range = document.querySelector('.recording-position');
        return video?.paused && video.readyState >= 2 && !video.seeking && video.videoWidth === width &&
          Math.abs(video.currentTime - seconds) < .5 && range && Math.abs(range.valueAsNumber - clock) <= 1;
      }, [width, seconds, clock], {timeout: 12000});
    } catch (error) {
      console.error('Playback position', { expected: {width, seconds, clock}, actual: await page.evaluate(() => {
        const video = document.querySelector('video');
        return {width: video?.videoWidth, time: video?.currentTime, paused: video?.paused, seeking: video?.seeking,
          ready: video?.readyState, clock: document.querySelector('.recording-position')?.value,
          status: document.querySelector('.recording-video [role=status]')?.textContent};
      })});
      throw error;
    }
  };
  const first = timeline.parts[0].seconds;
  await checkPosition(320, 0, 0);
  assert.equal(await button.isVisible(), false);
  await page.getByText('Playback options', {exact: true}).click();
  await button.click();
  await checkPosition(426, 0, first);
  await seek.press('Home');
  await checkPosition(320, 0, 0);

  // Seek repeatedly without waiting for any fragment or decoder acknowledgment.
  await video.focus();
  for (const key of ['ArrowRight', 'ArrowRight', 'ArrowLeft', 'ArrowRight']) await page.keyboard.press(key);
  const target = 20;
  await checkPosition(target >= first ? 426 : 320, target >= first ? target - first : target, target);

  await seek.press('Home');
  await checkPosition(320, 0, 0);
  await page.getByRole('button', {name: 'Play', exact: true}).click();
  await page.waitForFunction(() => {
    const media = document.querySelector('video');
    return media && !media.paused && media.videoWidth === 426 && media.currentTime > 1.25 &&
      media.getVideoPlaybackQuality().totalVideoFrames > 0;
  }, null, {timeout: (first + 16) * 1000});

  const user = await (await context.request.get(origin + '/api/v1/session')).json();
  await page.getByRole('button', {name: 'Pause', exact: true}).click();
  await page.waitForFunction(([actor, id, boundary]) => {
    const marks = JSON.parse(localStorage.getItem('dvr.watch-progress.v1.' + actor) ?? '[]');
    return document.querySelector('video')?.paused && marks.some(mark => mark.id === id && mark.seconds >= boundary);
  }, [user.userId, recording, first]);
  await page.getByRole('button', {name: 'Back to recordings'}).click();
  const resume = page.getByRole('button', {name: /^Resume at /});
  await resume.waitFor();
  const saved = await page.evaluate(([actor, id]) => {
    const marks = JSON.parse(localStorage.getItem('dvr.watch-progress.v1.' + actor) ?? '[]');
    return marks.find(mark => mark.id === id)?.seconds;
  }, [user.userId, recording]);
  assert.ok(saved >= first - 0.01, 'bookmark uses the combined recording clock');
  await resume.click();
  await checkPosition(426, saved - first, saved);
  await page.reload();
  await checkPosition(426, saved - first, saved);
  await page.getByRole('button', {name: 'Start over'}).click();
  await checkPosition(320, 0, 0);
  assert.ok(await video.evaluate(element => document.activeElement === element), 'Start over retains keyboard focus');

  // Another account's local data must not turn this account's Watch button into Resume.
  await page.evaluate(id => localStorage.setItem('dvr.watch-progress.v1.test-other-account',
    JSON.stringify([{id, seconds: 10}])), recording);
  await page.getByRole('button', {name: 'Back to recordings'}).click();
  await page.getByRole('button', {name: 'Watch', exact: true}).click();
  await checkPosition(320, 0, 0);

  // Model a growing capture whose primary failed before sealing any media.
  // Play the real alternate manifest after the first timeline refresh.
  const alternate = timeline.parts[1];
  assert.ok(alternate.id > 0);
  await page.route('**/recordings/*/playback-sessions', async route => {
    const response = await route.fetch();
    const receipt = await response.json();
    await route.fulfill({response, json: {...receipt, timeline: {finalized: false, parts: []}}});
  });
  await page.route('**/playback-sessions/*/timeline', route =>
    route.fulfill({json: {finalized: true, parts: [alternate]}}));
  await page.reload();
  await page.waitForFunction(() => {
    const media = document.querySelector('video');
    return media && media.readyState >= 2 && media.videoWidth === 426;
  }, null, {timeout: 15000});

  await page.getByRole('button', {name: 'Back to recordings'}).click();
  const card = page.getByRole('article').filter({has: page.getByRole('heading', {name: 'Fallback fixture', exact: true})});
  await card.getByRole('button', {name: 'Find another airing'}).click();
  await page.getByRole('heading', {name: 'Results for “Fallback fixture”'}).waitFor();
  await page.waitForFunction(() => document.querySelector('#core-search')?.value === 'Fallback fixture');
  const repeat = page.getByRole('button', {name: 'Fallback fixture', exact: true});
  await repeat.waitFor();
  assert.match(await repeat.innerText(), /1 broadcast/);
  console.log(JSON.stringify({browserSeek: 'forward-backward-rapid', continuousSwitch: true, initiallyEmptyTimeline: true,
    resumedAlternateAfterReload: true, clearedByStartOver: true, actorScoped: true, foundAnotherAiring: true}));
} finally {
  await browser.close();
}
