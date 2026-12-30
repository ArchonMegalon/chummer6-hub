import { expect, test, type Browser, type Page } from 'playwright/test';
import { writeJsonArtifact } from './ux-artifacts';

const baseUrl = process.env.BASE_URL?.trim() || 'https://chummer.run';

async function openPublicPage(browser: Browser, route: string) {
  let lastNetworkError: unknown;
  for (let attempt = 0; attempt < 6; attempt += 1) {
    const page = await browser.newPage({ baseURL: baseUrl });
    try {
      await page.goto(route, { waitUntil: 'domcontentloaded' });
      return page;
    } catch (error) {
      const message = error instanceof Error ? error.message : String(error);
      await page.close().catch(() => undefined);
      if (!message.includes('ERR_NETWORK_CHANGED')) {
        throw error;
      }
      lastNetworkError = error;
      await new Promise(resolve => setTimeout(resolve, 750 * (attempt + 1)));
    }
  }
  throw lastNetworkError instanceof Error
    ? lastNetworkError
    : new Error(String(lastNetworkError));
}

async function expectAndroidStarterHelp(page: Page) {
  const help = page.getByRole('link', { name: 'Android 0.1.530 · Starter suggestions help', exact: true });
  await expect(help).toBeVisible();
  await expect(help).toHaveAttribute('href', 'https://chummer6.documentationai.com/introduction');
  await expect(help).toHaveAttribute('referrerpolicy', 'no-referrer');
  await expect(help).toHaveAttribute('rel', 'noopener noreferrer');
}

test('help, contact, and participate keep public and private paths clear', async ({ request, browser }) => {
  test.setTimeout(90000);

  const helpResponse = await request.get(`${baseUrl}/help`);
  const contactResponse = await request.get(`${baseUrl}/contact`);
  const participateResponse = await request.get(`${baseUrl}/participate`);
  const participateBoardResponse = await request.get(`${baseUrl}/participate/board`);
  const participateFrameResponse = await request.get(`${baseUrl}/participate/frame`);

  expect(helpResponse.status()).toBe(200);
  expect(contactResponse.status()).toBe(200);
  expect(participateResponse.status()).toBe(200);
  expect(participateBoardResponse.status()).toBe(200);
  expect(participateFrameResponse.status()).toBe(200);

  const helpRobots = helpResponse.headers()['x-robots-tag'] || '';
  const contactRobots = contactResponse.headers()['x-robots-tag'] || '';
  const participateRobots = participateResponse.headers()['x-robots-tag'] || '';
  const participateText = await participateResponse.text();
  const participateBoardText = await participateBoardResponse.text();
  const participateFrameText = await participateFrameResponse.text();

  expect(helpRobots).toContain('index');
  expect(contactRobots).toContain('index');
  expect(participateText).toContain('Participate');
  expect(participateText).not.toContain('Public requests, clear bugs, useful ideas.');
  expect(participateText.includes('data-chummer-participate-frame') || participateText.includes('Board offline right now')).toBeTruthy();
  expect(participateText).not.toContain('Public requests, clear bugs, useful ideas.');
  expect(participateText).not.toContain('<p class="eyebrow">Board</p>');
  expect(participateText).not.toContain('ProductLift');
  expect(new URL(participateBoardResponse.url()).pathname).toBe('/participate');
  expect(participateBoardText).toContain('Participate');
  expect(participateBoardText).not.toContain('Public requests, clear bugs, useful ideas.');
  expect(participateBoardText.includes('data-chummer-participate-frame') || participateBoardText.includes('Board offline right now')).toBeTruthy();
  expect(participateBoardText).not.toContain('Public requests, clear bugs, useful ideas.');
  expect(participateBoardText).not.toContain('<p class="eyebrow">Board</p>');
  expect(participateBoardText).not.toContain('ProductLift');
  expect(new URL(participateFrameResponse.url()).pathname).toBe('/participate/board');
  expect(new URL(participateFrameResponse.url()).search).toContain('embed=1');
  expect(participateFrameText).toContain('<base href="/participate/board/"');
  expect(participateFrameText).not.toContain('productlift.dev');
  expect(participateFrameText).not.toContain('support@productlift.dev');
  expect(participateBoardText).not.toContain('/auth/google/start?next=');

  const helpPage = await openPublicPage(browser, '/help');
  await expect(helpPage.getByRole('heading', { name: 'What is wrong?' })).toBeVisible();
  await expect(helpPage.locator('body')).toContainText('Pick the next step');
  await expect(helpPage.getByRole('link', { name: 'Open downloads' })).toBeVisible();
  await expect(helpPage.getByRole('link', { name: 'Read the FAQ' })).toBeVisible();
  await expectAndroidStarterHelp(helpPage);
  const answers = helpPage.getByRole('region', { name: 'Starter suggestions on Android' });
  await expect(answers).toContainText('Play Internal 0.1.530 · SR5 Priority and Sum-to-Ten');
  await expect(answers.locator('details')).toHaveCount(7);
  await expect(answers.locator('form, input, iframe, script')).toHaveCount(0);
  const topics = [
    ['I tapped Send', 'do not send another request', 'introduction'],
    ['How do I stop', 'Wait for confirmation from the service', 'introduction'],
    ['Will Check save status', 'Check original AI request', 'introduction'],
    ['Why couldn’t the app', 'No suggestion request was sent', 'quickstart'],
    ['Can I continue', 'continue building manually', 'quickstart'],
    ['How do I request three seats', 'enter 1 for Minimum drone Pilot', 'help-center'],
    ['Why is Use preferences', 'do not resend', 'help-center'],
  ];
  for (const [question, instruction, guide] of topics) {
    const item = answers.locator('details').filter({ has: helpPage.locator('summary', { hasText: question }) });
    await item.locator('summary').click();
    await expect(item.locator('p').first()).toBeVisible();
    await expect(item.locator('p').first()).toContainText(instruction);
    const link = item.getByRole('link');
    await expect(link).toHaveAttribute('href', `https://chummer6.documentationai.com/${guide}`);
    await expect(link).toHaveAttribute('referrerpolicy', 'no-referrer');
    await expect(link).toHaveAttribute('rel', 'noopener noreferrer');
  }
  await helpPage.close();

  const contactPage = await openPublicPage(browser, '/contact');
  await expect(contactPage.getByRole('heading', { name: 'Contact' })).toBeVisible();
  await expect(contactPage.getByRole('heading', { name: 'Email us' })).toBeVisible();
  await expect(contactPage.locator('body')).toContainText('Normal questions and feedback belong in the Chummer5 server.');
  await expect(contactPage.locator('body')).not.toContainText('Public ideas go to Participate. Private problems stay here.');
  await expect(contactPage.locator('body')).not.toContainText('Public requests belong on Participate.');
  await expect(contactPage.getByRole('link', { name: 'Open Discord' })).toBeVisible();
  await expect(contactPage.getByRole('link', { name: 'Open private form' })).toHaveCount(0);
  await expect(contactPage.locator('#android-starter-answers')).toHaveCount(0);
  await contactPage.close();

  const participatePage = await openPublicPage(browser, '/participate');
  await expect(participatePage.getByRole('heading', { name: 'Participate' })).toBeVisible();
  await expect(participatePage.locator('body')).not.toContainText('Public requests, clear bugs, useful ideas.');
  await expect(participatePage.locator('[data-chummer-participate-frame], .participate-board-fallback')).toHaveCount(1);
  await expect(participatePage.locator('body')).not.toContainText('ProductLift');
  await expectAndroidStarterHelp(participatePage);
  await participatePage.close();

  const participateMode = participateText.includes('data-chummer-participate-frame')
    ? 'first_party_productlift_proxy'
    : 'first_party_proxy_offline_fallback';

  writeJsonArtifact('HELP_CONTACT_PARTICIPATE_E2E.generated.json', {
    generated_at_utc: new Date().toISOString(),
    status: 'pass',
    base_url: baseUrl,
    help_status: helpResponse.status(),
    contact_status: contactResponse.status(),
    participate_status: participateResponse.status(),
    help_robots: helpRobots,
    contact_robots: contactRobots,
    participate_robots: participateRobots,
    participate_mode: participateMode,
  });
});
