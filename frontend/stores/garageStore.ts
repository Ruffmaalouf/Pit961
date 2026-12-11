import { create } from 'zustand';
import type { GarageProfileDto } from '@/types/api';

/**
 * The signed-in garage's profile, loaded once after authentication (see
 * hooks/useGarageProfile.ts). Everything outside the invoice screens formats
 * money with this currency; invoice screens use the currency on the invoice DTOs.
 *
 * The fallbacks are used until the profile arrives or if loading fails, so
 * rendering is never blocked on it. They are display defaults only (the server's
 * own defaults) and are never recorded as a loaded profile.
 */
export const FALLBACK_CURRENCY = 'USD';
/** Server default for GarageSettings.DiscountLimitPercent (manager discount cap, percent). */
export const FALLBACK_DISCOUNT_LIMIT_PERCENT = 15;
/** Server default for GarageSettings.EstimateApprovalThreshold. */
export const FALLBACK_ESTIMATE_APPROVAL_THRESHOLD = 500;

export interface GarageState {
  profile: GarageProfileDto | null;
  currency: string;
  discountLimitPercent: number;
  estimateApprovalThreshold: number;
  setProfile: (profile: GarageProfileDto) => void;
  reset: () => void;
}

/** A finite, non-negative number from the wire, else the fallback. */
function numberOr(value: unknown, fallback: number): number {
  return typeof value === 'number' && Number.isFinite(value) && value >= 0 ? value : fallback;
}

export const useGarageStore = create<GarageState>((set) => ({
  profile: null,
  currency: FALLBACK_CURRENCY,
  discountLimitPercent: FALLBACK_DISCOUNT_LIMIT_PERCENT,
  estimateApprovalThreshold: FALLBACK_ESTIMATE_APPROVAL_THRESHOLD,
  setProfile: (profile) =>
    set({
      profile,
      currency: profile.currency?.trim() ? profile.currency.trim() : FALLBACK_CURRENCY,
      discountLimitPercent: numberOr(profile.discountLimitPercent, FALLBACK_DISCOUNT_LIMIT_PERCENT),
      estimateApprovalThreshold: numberOr(profile.estimateApprovalThreshold, FALLBACK_ESTIMATE_APPROVAL_THRESHOLD),
    }),
  reset: () =>
    set({
      profile: null,
      currency: FALLBACK_CURRENCY,
      discountLimitPercent: FALLBACK_DISCOUNT_LIMIT_PERCENT,
      estimateApprovalThreshold: FALLBACK_ESTIMATE_APPROVAL_THRESHOLD,
    }),
}));

/** The garage's ISO currency code ('USD' until the profile has loaded). */
export function useGarageCurrency(): string {
  return useGarageStore((state) => state.currency);
}

/** Manager discount cap in percent (15 until the profile has loaded). */
export function useDiscountLimitPercent(): number {
  return useGarageStore((state) => state.discountLimitPercent);
}

/** Pre-discount subtotal above which an estimate needs owner approval (500 until the profile has loaded). */
export function useEstimateApprovalThreshold(): number {
  return useGarageStore((state) => state.estimateApprovalThreshold);
}
