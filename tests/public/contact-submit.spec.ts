import { expect, test } from 'playwright/test';
import { writeJsonArtifact } from './ux-artifacts';

const baseUrl = process.env.BASE_URL?.trim() || 'https://chummer.run';

test('contact offers private email and Discord without a support ticket', async ({ page }) => {
  await page.goto(`${baseUrl}/contact`, { waitUntil: 'domcontentloaded' });

  await expect(page.getByRole('heading', { name: 'Contact' })).toBeVisible();
  const form = page.locator('#contact-message');
  await expect(form.getByLabel('Your email')).toHaveAttribute('type', 'email');
  await expect(form.getByLabel('Title')).toBeVisible();
  await expect(form.getByLabel('Message')).toBeVisible();
  await expect(form.locator('input[name="__RequestVerificationToken"]')).toHaveCount(1);
  await expect(form.getByRole('button', { name: 'Send message' })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Open Discord' })).toBeVisible();
  await expect(page.locator('#support-intake')).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Send support request' })).toHaveCount(0);

  writeJsonArtifact('CONTACT_PUBLIC_DISCORD_E2E.generated.json', {
    generated_at_utc: new Date().toISOString(),
    status: 'pass',
    base_url: baseUrl,
    path: new URL(page.url()).pathname,
  });
});
