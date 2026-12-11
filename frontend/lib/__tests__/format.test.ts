import { describe, expect, it } from 'vitest';
import { formatAmount, formatDate, formatMoney, formatStamp, normalizeDecimalInput, roundMoney } from '@/lib/format';

describe('formatMoney', () => {
  it('formats a valid ISO currency code', () => {
    expect(formatMoney(60, 'USD')).toBe('$60.00');
  });

  it('falls back to a plain number plus the code instead of throwing on an invalid currency', () => {
    expect(() => formatMoney(60, 'not-a-currency')).not.toThrow();
    expect(formatMoney(60, 'not-a-currency')).toBe('60.00 not-a-currency');
    expect(formatMoney(60, '')).toBe('60.00');
  });
});

describe('formatStamp', () => {
  it('returns a dash for null or invalid input', () => {
    expect(formatStamp(null)).toBe('—');
    expect(formatStamp('not a date')).toBe('—');
  });
  it('formats a valid ISO instant', () => {
    expect(formatStamp('2026-01-01T10:00:00.000Z')).not.toBe('—');
  });
});

describe('formatAmount', () => {
  it('prints a plain grouped two-decimal number when no currency is known', () => {
    expect(formatAmount(1234.5)).toBe('1,234.50');
    expect(formatAmount(0, null)).toBe('0.00');
  });
  it('uses the currency when one is supplied', () => {
    expect(formatAmount(60, 'USD')).toBe('$60.00');
  });
});

describe('formatDate', () => {
  it('returns a dash for null or invalid input and a date otherwise', () => {
    expect(formatDate(undefined)).toBe('—');
    expect(formatDate('nope')).toBe('—');
    expect(formatDate('2026-03-04T12:00:00.000Z')).toMatch(/2026/);
  });
});

describe('normalizeDecimalInput', () => {
  it('reads a single comma as the decimal separator', () => {
    expect(normalizeDecimalInput('10,50')).toBe('10.50');
    expect(normalizeDecimalInput(' 7,5 ')).toBe('7.5');
    expect(normalizeDecimalInput('0,5')).toBe('0.5');
  });
  it('leaves dot decimals untouched', () => {
    expect(normalizeDecimalInput('10.50')).toBe('10.50');
    expect(normalizeDecimalInput('10')).toBe('10');
  });
  it('does not guess at thousands separators or malformed input', () => {
    expect(normalizeDecimalInput('1,234.50')).toBe('1,234.50');
    expect(normalizeDecimalInput('1,2,3')).toBe('1,2,3');
    expect(normalizeDecimalInput('')).toBe('');
  });
});

describe('roundMoney', () => {
  it('rounds half away from zero without binary-float error', () => {
    expect(roundMoney(1.5, 0.35)).toBe(0.53);
    expect(roundMoney(3, 0.175)).toBe(0.53);
    expect(roundMoney(1.005, 1)).toBe(1.01);
    expect(roundMoney(0.1, 3)).toBe(0.3);
    expect(roundMoney(2, 50)).toBe(100);
    expect(roundMoney(1.333, 3)).toBe(4);
  });

  it('handles negative, zero and non-finite input', () => {
    expect(roundMoney(-1.5, 0.35)).toBe(-0.53);
    expect(roundMoney(1.5, -0.35)).toBe(-0.53);
    expect(roundMoney(-1.5, -0.35)).toBe(0.53);
    expect(roundMoney(0, 99.99)).toBe(0);
    expect(Object.is(roundMoney(-0.001, 1), 0)).toBe(true);
    expect(roundMoney(Number.NaN, 5)).toBe(0);
  });
});
