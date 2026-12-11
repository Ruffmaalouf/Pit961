/**
 * Money formatting that cannot throw. `Intl.NumberFormat` raises a RangeError
 * for a malformed currency code, which would otherwise take the whole page
 * render down; fall back to a plain two-decimal number followed by the code.
 */
export function formatMoney(value: number, currency: string): string {
  try {
    return new Intl.NumberFormat('en-US', { style: 'currency', currency, maximumFractionDigits: 2 }).format(value);
  } catch {
    const amount = Number.isFinite(value) ? value.toFixed(2) : '—';
    const code = currency?.trim();
    return code ? `${amount} ${code}` : amount;
  }
}

/**
 * An amount whose currency may be unknown (a page total over rows of mixed
 * currencies). Prints a plain grouped two-decimal number when no currency is
 * given; otherwise defers to formatMoney.
 */
export function formatAmount(value: number, currency?: string | null): string {
  if (currency && currency.trim()) return formatMoney(value, currency.trim());
  if (!Number.isFinite(value)) return '—';
  return value.toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

/**
 * Normalises a typed money amount so a comma works as the decimal separator:
 * "10,50" becomes "10.50". Only a single comma with no dot is rewritten; anything
 * else (e.g. "1,234.50", "1,2,3") is returned trimmed and left for the caller's
 * validation to reject, so a thousands separator is never silently misread.
 */
export function normalizeDecimalInput(text: string): string {
  const trimmed = text.trim();
  if (!trimmed.includes('.') && trimmed.split(',').length === 2) return trimmed.replace(',', '.');
  return trimmed;
}

/** Calendar date ("Dec 11, 2026"); '—' for null/invalid. */
export function formatDate(value: string | null | undefined): string {
  if (!value) return '—';
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return '—';
  return date.toLocaleDateString('en-US', { month: 'short', day: 'numeric', year: 'numeric' });
}

/** Short local timestamp ("Dec 11, 14:20") for work-item lifecycle times; '—' for null/invalid. */
export function formatStamp(value: string | null | undefined): string {
  if (!value) return '—';
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return '—';
  return date.toLocaleString([], { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });
}

/** Splits a finite number into sign, unscaled integer digits and decimal scale, using its shortest decimal text. */
function toScaled(value: number): { negative: boolean; digits: bigint; scale: number } {
  let text = Math.abs(value).toString();
  if (/e/i.test(text)) text = Math.abs(value).toFixed(12);
  const [whole, frac = ''] = text.split('.');
  return { negative: value < 0, digits: BigInt(whole + frac), scale: frac.length };
}

/**
 * Draft-only line total: quantity x unit rounded to 2 places, half away from
 * zero, with no binary-float error (1.5 x 0.35 = 0.53, 1.005 x 1 = 1.01). Saved
 * lines must use the server's `lineTotal` / `lineCostTotal` instead; this exists
 * for the live preview of lines that have not been saved yet. Non-finite -> 0.
 */
export function roundMoney(quantity: number, unit: number): number {
  if (!Number.isFinite(quantity) || !Number.isFinite(unit)) return 0;
  const a = toScaled(quantity);
  const b = toScaled(unit);
  const product = a.digits * b.digits;
  const scale = a.scale + b.scale;
  let cents: bigint;
  if (scale <= 2) {
    cents = product * 10n ** BigInt(2 - scale);
  } else {
    const divisor = 10n ** BigInt(scale - 2);
    cents = product / divisor;
    if ((product % divisor) * 2n >= divisor) cents += 1n;
  }
  if (cents === 0n) return 0;
  const result = Number(cents) / 100;
  return a.negative !== b.negative ? -result : result;
}
