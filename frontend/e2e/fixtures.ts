/**
 * Shared e2e constants.
 *
 * SEEDED DEVELOPMENT ACCOUNT ONLY. This is the real development seed account
 * from the backend's dev data — it must never be used against staging or
 * production, and no other credentials belong in this repository.
 */
export const SEEDED_DEV_USER = {
  email: 'ralph@performanceautogarage.example',
  password: 'DevSeed-Pass1!',
} as const;

/** Same seeded dev database, a manager-role account (all seeded users share
 * DevelopmentSeeder's one dev password) — used only where a spec needs to
 * prove real Manager-vs-Owner behavior through an actual browser login,
 * e.g. the P2-WP4 discount-cap/clear-approval journey. */
export const SEEDED_DEV_MANAGER = {
  email: 'rima.haddad@performanceautogarage.example',
  password: 'DevSeed-Pass1!',
} as const;

/** Same seeded dev database, a mechanic-role account (DevelopmentSeeder's
 * "Ahmed Hassan"). All seeded users share the one dev password, so it is
 * referenced from SEEDED_DEV_USER rather than written out again — used only
 * to prove the own-task-only Mechanic flow through a real browser login. */
export const SEEDED_DEV_MECHANIC = {
  email: 'ahmed.hassan@performanceautogarage.example',
  name: 'Ahmed Hassan',
  password: SEEDED_DEV_USER.password,
} as const;

/**
 * Base URL of the backend the app under test is talking to. Used only to read
 * the branding config directly so the e2e assertions compare the UI against
 * the live API response rather than a hardcoded product name.
 */
export const API_BASE_URL = process.env.VITE_API_BASE_URL ?? 'http://localhost:5289';

export interface BrandingConfigResponse {
  productDisplayName: string;
  emailFromName: string;
  logoUrl: string;
  supportEmail: string;
}
