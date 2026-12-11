import { expect, test } from '@playwright/test';
import { SEEDED_DEV_USER } from './fixtures';

/** Read-only real-stack regression: no customer, vehicle, job or financial writes. */
test('navigation preference, short screens and mobile layout remain usable', async ({ page }) => {
  await page.emulateMedia({ reducedMotion: 'no-preference' });
  await page.setViewportSize({ width: 1440, height: 1000 });
  await page.goto('/login');
  await page.getByLabel('Email').fill(SEEDED_DEV_USER.email);
  await page.getByLabel('Password').fill(SEEDED_DEV_USER.password);
  await page.getByRole('button', { name: 'Log in' }).click();
  await expect(page).toHaveURL(/\/floor$/);
  await page.getByTestId('nav-item-customers').click();
  await expect(page.getByTestId('customer-search-input')).toBeVisible();

  const rotor = page.locator('.kinetic-wheel__rotor');
  await expect(rotor).toBeAttached();
  await expect.poll(() => rotor.evaluate(el => getComputedStyle(el).animationName)).toBe('kinetic-wheel-roll');
  await page.getByRole('button', { name: 'Pause 3D motion' }).click();
  await expect.poll(() => rotor.evaluate(el => getComputedStyle(el).animationName)).toBe('none');
  await page.reload();
  await expect(page.getByRole('button', { name: 'Enable 3D motion' })).toHaveAttribute('aria-pressed', 'false');
  await page.getByRole('button', { name: 'Enable 3D motion' }).click();
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await expect(page.getByRole('button', { name: 'Enable 3D motion' })).toBeDisabled();
  await expect.poll(() => rotor.evaluate(el => getComputedStyle(el).animationName)).toBe('none');
  await page.emulateMedia({ reducedMotion: 'no-preference' });

  const sidebar = page.getByTestId('app-sidebar');
  await expect(sidebar).toHaveAttribute('data-compact', 'false');
  await page.getByRole('button', { name: 'Collapse navigation' }).click();
  await expect(sidebar).toHaveAttribute('data-compact', 'true');
  await page.reload();
  await expect(page).toHaveURL(/\/customers$/);
  await expect(sidebar).toHaveAttribute('data-compact', 'true');

  // A short viewport must not make the bottom navigation or account unreachable.
  await page.setViewportSize({ width: 912, height: 710 });
  await page.getByTestId('nav-item-reports').scrollIntoViewIfNeeded();
  await expect(page.getByTestId('nav-item-reports')).toBeInViewport();
  await expect(page.getByRole('button', { name: 'Open account' })).toBeInViewport();

  // Save an expanded desktop preference, then shrink to a phone width.
  await page.getByRole('button', { name: 'Expand navigation' }).click();
  await expect(sidebar).toHaveAttribute('data-compact', 'false');
  await page.setViewportSize({ width: 375, height: 812 });
  await expect(sidebar).toHaveAttribute('data-compact', 'true');
  await expect(page.getByRole('button', { name: 'Expand navigation' })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Search garage' })).toBeInViewport();
  await expect(page.getByRole('button', { name: 'View alerts' })).toBeInViewport();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);

  await page.setViewportSize({ width: 1440, height: 1000 });
  await expect(sidebar).toHaveAttribute('data-compact', 'false');
  await page.getByTestId('nav-item-customers').scrollIntoViewIfNeeded();
  await expect(page.getByTestId('nav-item-customers')).toHaveAttribute('aria-current', 'page');
  // P2-WP6: Money is a live destination for the owner; unbuilt sections stay disabled.
  await expect(page.getByTestId('nav-item-money')).toHaveAttribute('href', '/money');
  await expect(page.getByTestId('nav-item-parts')).toHaveAttribute('aria-disabled', 'true');
  await page.getByTestId('nav-item-floor').click();
  const hall = page.getByRole('region', { name: 'Shop hall', exact: true });
  await expect(hall).toBeVisible();
  await expect.poll(() => page.locator('.hall-backdrop').evaluate((el: HTMLImageElement) => el.complete && el.naturalWidth > 0)).toBe(true);
  await page.setViewportSize({ width: 375, height: 812 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  await expect(page.locator('.hall-inspector')).toBeVisible();
});
