import { useCallback, useEffect, useId, useRef, useState } from 'react';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { FieldError } from '@/components/ui/field-error';
import { Input } from '@/components/ui/input';
import { Select } from '@/components/ui/select';
import { Spinner } from '@/components/ui/spinner';
import * as estimatesApi from '@/features/estimates/api';
import { conflictMessage } from '@/lib/conflict';
import { formatMoney } from '@/lib/format';
import {
  canApplyDiscount,
  canClearOwnerApproval,
  canManageEstimates,
  canSeeEstimateCost,
  canViewPrices,
} from '@/lib/permissions';
import { useAuthStore } from '@/stores/authStore';
import { useDiscountLimitPercent, useEstimateApprovalThreshold, useGarageCurrency } from '@/stores/garageStore';
import { ApiError } from '@/services/apiClient';
import {
  ESTIMATE_APPROVAL_METHODS,
  ESTIMATE_ITEM_TYPES,
  ESTIMATE_STATUS_LABELS,
  type EstimateDto,
  type EstimateItemApprovalStatus,
  type EstimateItemRequest,
} from '@/types/api';
import {
  validateDiscountPercent,
  validateEstimateItems,
  validatePartialApproval,
  type DraftEstimateItem,
  type EstimateItemErrors,
} from '@/validation/estimateForm';

const GENERIC_ERROR = 'Something went wrong. Please try again.';

/** Server-redacted money arrives as null: never format it (no fake zero amount). */
function moneyOrNull(n: number | null, currency: string): string | null {
  return n == null ? null : formatMoney(n, currency);
}

function errorMessage(err: unknown): string {
  return err instanceof ApiError ? err.title : GENERIC_ERROR;
}

/** Stable per-row keys so removing/reordering draft rows never re-uses another row's input state. */
let draftKeyCounter = 0;
function nextDraftKey(): string {
  draftKeyCounter += 1;
  return `draft-${draftKeyCounter}`;
}

function emptyItem(sortOrder: number): DraftEstimateItem {
  return {
    key: nextDraftKey(),
    type: 'labor',
    description: '',
    partNumber: null,
    quantity: 1,
    unitCost: 0,
    unitPrice: 0,
    sortOrder,
  };
}

/** Starts an edit from the saved lines, keeping each line's id (so the server can match
 * it to the stored line, and keep its cost for a role that cannot see cost) and the
 * fields the request accepts (never approvalStatus). Returns null when a line's PRICE is
 * redacted (null — mechanic-shaped data): re-saving would have to invent figures, so
 * editing is not offered. A null COST only blocks editing for a role that is meant to
 * see cost; an advisor never receives cost and edits without it. */
function toDraftItems(items: EstimateDto['items'], costVisible: boolean): DraftEstimateItem[] | null {
  const drafts: DraftEstimateItem[] = [];
  for (const item of items) {
    if (item.unitPrice == null) return null;
    if (costVisible && item.unitCost == null) return null;
    drafts.push({
      key: nextDraftKey(),
      id: item.id,
      type: item.type,
      description: item.description,
      partNumber: item.partNumber,
      quantity: item.quantity,
      unitCost: item.unitCost ?? 0,
      unitPrice: item.unitPrice,
      sortOrder: item.sortOrder,
    });
  }
  return drafts;
}

/** Builds the request lines. Existing lines carry their `id`; new lines omit it. A role that
 * cannot see cost never sends `unitCost` at all (the server keeps/sets the cost itself). */
function toItemRequests(items: DraftEstimateItem[], costVisible: boolean): EstimateItemRequest[] {
  return items.map((item, index) => ({
    ...(item.id ? { id: item.id } : {}),
    type: item.type,
    description: item.description.trim(),
    partNumber: item.type === 'part' ? item.partNumber?.trim() || null : null,
    quantity: item.quantity,
    ...(costVisible ? { unitCost: item.unitCost } : {}),
    unitPrice: item.unitPrice,
    sortOrder: index,
  }));
}

function estimateTone(status: string): 'neutral' | 'accent' | 'success' | 'warning' | 'critical' {
  if (status === 'pending_owner_approval') return 'warning';
  if (status === 'approved') return 'success';
  if (status === 'rejected') return 'critical';
  if (status === 'superseded') return 'neutral';
  return 'accent';
}

/**
 * P2-WP4. Job Detail's Estimate/Money workflow: create → edit line items →
 * see server-computed subtotal/total → apply a discount → submit for
 * approval → (above the garage's approval threshold) see a distinct PENDING OWNER APPROVAL state →
 * Owner clears it → record the customer's separate decision → re-quote as a
 * new revision when needed. No endpoint here ever sends a client-computed
 * Total/DiscountAmount, or an approval-owned Status value — see
 * features/estimates/api.ts's doc comment. Design per
 * DESIGN_IMPLEMENTATION_DIFFERENCES.md §11 (P2-WP9 audit): discount is a
 * single inline control near the total (no modal); the Owner-approval gate
 * is a visually distinct amber banner + a separate action, never the same
 * control as the discount step.
 *
 * The manager discount cap and the owner-approval threshold come from the garage
 * profile (D6) — UX copy/validation only; the server decides.
 *
 * Role-aware: owner/manager/advisor write; accountant gets a read-only view
 * with prices and cost; mechanic never reaches estimates (the job page does not
 * mount this section for them). Estimate cost is visible to owner and accountant
 * only (D5): the manager edits like the advisor, cost-free. The server still
 * answers 403 for anything else and that title is shown in the error banner.
 */
export function EstimateSection({ jobId, onEstimateChange }: { jobId: string; onEstimateChange?: (estimate: EstimateDto | null) => void }) {
  const role = useAuthStore((s) => s.user?.role);
  const isOwner = canClearOwnerApproval(role);
  const canManage = canManageEstimates(role);
  const canDiscount = canApplyDiscount(role);
  const showPrices = canViewPrices(role);
  const costVisible = canSeeEstimateCost(role);
  const currency = useGarageCurrency();
  const discountCap = useDiscountLimitPercent();
  const approvalThreshold = useEstimateApprovalThreshold();
  const money = (n: number) => formatMoney(n, currency);

  const decisionId = useId();
  const channelId = useId();
  const nameId = useId();

  const [revisions, setRevisions] = useState<EstimateDto[] | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [busy, setBusy] = useState<
    'create' | 'items' | 'discount' | 'submit' | 'clear' | 'customer' | 'revision' | null
  >(null);

  const [draftItems, setDraftItems] = useState<DraftEstimateItem[] | null>(null);
  const [itemsSubmitted, setItemsSubmitted] = useState(false);
  const [discountPercent, setDiscountPercent] = useState('');
  const [discountError, setDiscountError] = useState<string | null>(null);
  const [customerDecision, setCustomerDecision] = useState('approved');
  const [customerMethod, setCustomerMethod] = useState(ESTIMATE_APPROVAL_METHODS[0].value);
  const [customerName, setCustomerName] = useState('');
  const [approvedLineIds, setApprovedLineIds] = useState<string[]>([]);
  const [partialError, setPartialError] = useState<string | null>(null);

  const loadSeq = useRef(0);

  const load = useCallback(() => {
    // Sequence guard: only the newest request (for the current jobId) may write state.
    const seq = ++loadSeq.current;
    setLoadError(null);
    estimatesApi
      .listEstimatesByJob(jobId)
      .then((list) => {
        if (seq === loadSeq.current) setRevisions(list);
      })
      .catch((err) => {
        if (seq === loadSeq.current) setLoadError(errorMessage(err));
      });
  }, [jobId]);

  useEffect(() => {
    setRevisions(null);
    setDraftItems(null);
    setItemsSubmitted(false);
    setActionError(null);
    setDiscountPercent('');
    setDiscountError(null);
    setApprovedLineIds([]);
    setPartialError(null);
    load();
  }, [load]);

  const active = revisions?.find((r) => r.status !== 'superseded') ?? null;
  const superseded = (revisions ?? []).filter((r) => r.status === 'superseded');

  useEffect(() => {
    onEstimateChange?.(active);
  }, [active, onEstimateChange]);

  const itemErrors: Record<string, EstimateItemErrors> =
    draftItems && itemsSubmitted ? validateEstimateItems(draftItems, costVisible) : {};

  /** Replaces one revision with the server's updated copy (ignored if it belongs to another job). */
  function applyUpdated(updated: EstimateDto) {
    if (updated.jobId !== jobId) return;
    setRevisions((prev) => (prev ?? []).map((r) => (r.id === updated.id ? updated : r)));
  }

  /** An estimate write failed: show the message and, on a 409, also refresh the read view (open editors keep their typed input). */
  function reportWriteError(err: unknown) {
    if (err instanceof ApiError && err.status === 409) {
      setActionError(conflictMessage(err, 'This estimate was updated by someone else. Refreshing…'));
      load();
    } else {
      setActionError(errorMessage(err));
    }
  }

  function startEditing(items: DraftEstimateItem[]) {
    setItemsSubmitted(false);
    setDraftItems(items);
  }

  function cancelEditing() {
    setItemsSubmitted(false);
    setDraftItems(null);
  }

  async function handleStartCreate() {
    startEditing([emptyItem(0)]);
    setActionError(null);
  }

  async function handleCreate() {
    if (!draftItems || busy) return;
    setItemsSubmitted(true);
    if (Object.keys(validateEstimateItems(draftItems, costVisible)).length > 0) return;
    setActionError(null);
    setBusy('create');
    try {
      const created = await estimatesApi.createEstimate({
        jobId,
        type: 'standard',
        notes: null,
        items: toItemRequests(draftItems, costVisible),
      });
      if (created.jobId !== jobId) return;
      cancelEditing();
      setRevisions((prev) => [...(prev ?? []), created]);
    } catch (err) {
      reportWriteError(err);
    } finally {
      setBusy(null);
    }
  }

  async function handleSaveItems(estimateId: string) {
    if (!draftItems || busy) return;
    setItemsSubmitted(true);
    if (Object.keys(validateEstimateItems(draftItems, costVisible)).length > 0) return;
    setActionError(null);
    setBusy('items');
    try {
      const updated = await estimatesApi.replaceEstimateItems(estimateId, {
        items: toItemRequests(draftItems, costVisible),
      });
      cancelEditing();
      applyUpdated(updated);
    } catch (err) {
      reportWriteError(err);
    } finally {
      setBusy(null);
    }
  }

  async function handleApplyDiscount(estimateId: string) {
    if (busy || discountPercent === '') return;
    const invalid = validateDiscountPercent(discountPercent);
    setDiscountError(invalid);
    if (invalid) return;
    setActionError(null);
    setBusy('discount');
    try {
      const updated = await estimatesApi.applyDiscount(estimateId, { discountPercent: Number(discountPercent) });
      setDiscountPercent('');
      applyUpdated(updated);
    } catch (err) {
      reportWriteError(err);
    } finally {
      setBusy(null);
    }
  }

  async function handleSubmit(estimateId: string) {
    if (busy) return;
    setActionError(null);
    setBusy('submit');
    try {
      const updated = await estimatesApi.submitEstimate(estimateId);
      applyUpdated(updated);
    } catch (err) {
      reportWriteError(err);
    } finally {
      setBusy(null);
    }
  }

  async function handleClearOwnerApproval(estimateId: string) {
    if (busy) return;
    setActionError(null);
    setBusy('clear');
    try {
      const updated = await estimatesApi.clearOwnerApproval(estimateId);
      applyUpdated(updated);
    } catch (err) {
      reportWriteError(err);
    } finally {
      setBusy(null);
    }
  }

  async function handleRecordCustomerApproval(estimate: EstimateDto) {
    if (busy) return;
    const partial = customerDecision === 'partially_approved';
    // Only lines that still exist can be approved (a stale tick from another revision is dropped).
    const approvedItemIds = partial
      ? estimate.items.filter((item) => approvedLineIds.includes(item.id)).map((item) => item.id)
      : null;
    if (approvedItemIds) {
      const invalid = validatePartialApproval(approvedItemIds.length, estimate.items.length);
      setPartialError(invalid);
      if (invalid) return;
    }
    setActionError(null);
    setBusy('customer');
    try {
      const updated = await estimatesApi.recordCustomerApproval(estimate.id, {
        decision: customerDecision,
        approvalMethod: customerMethod,
        approvedByName: customerName.trim() || null,
        approvedItemIds,
      });
      setCustomerName('');
      setApprovedLineIds([]);
      setPartialError(null);
      applyUpdated(updated);
    } catch (err) {
      reportWriteError(err);
    } finally {
      setBusy(null);
    }
  }

  async function handleCreateRevision(estimateId: string) {
    if (busy) return;
    setActionError(null);
    setBusy('revision');
    try {
      const revision = await estimatesApi.createEstimateRevision(estimateId);
      if (revision.jobId !== jobId) return;
      setRevisions((prev) => [
        ...(prev ?? []).map((r) => (r.id === estimateId ? { ...r, status: 'superseded' } : r)),
        revision,
      ]);
    } catch (err) {
      reportWriteError(err);
    } finally {
      setBusy(null);
    }
  }

  function toggleApprovedLine(itemId: string, checked: boolean) {
    setPartialError(null);
    setApprovedLineIds((prev) => (checked ? [...prev.filter((id) => id !== itemId), itemId] : prev.filter((id) => id !== itemId)));
  }

  function updateDraftItem(index: number, patch: Partial<EstimateItemRequest>) {
    setDraftItems((prev) => (prev ? prev.map((it, i) => (i === index ? { ...it, ...patch } : it)) : prev));
  }

  function addDraftRow() {
    setDraftItems((prev) => (prev ? [...prev, emptyItem(prev.length)] : prev));
  }

  function removeDraftRow(index: number) {
    setDraftItems((prev) => (prev ? prev.filter((_, i) => i !== index) : prev));
  }

  const managerOverCap =
    role === 'manager' && discountPercent !== '' && Number(discountPercent) > discountCap;

  if (loadError) {
    return (
      <div
        className="rounded-panel border border-status-critical bg-[var(--status-critical-soft)] p-[17px]"
        data-testid="estimate-section-error"
      >
        <p className="font-sans text-[12.5px] text-status-critical">{loadError}</p>
        <Button variant="outline" size="sm" className="mt-2.5" onClick={load}>
          Try again
        </Button>
      </div>
    );
  }

  if (revisions === null) {
    return (
      <div
        className="flex items-center justify-center gap-2 rounded-panel border border-border-subtle bg-surface-card p-6 text-text-muted-2"
        data-testid="estimate-section-loading"
      >
        <Spinner />
        <span className="font-sans text-[13px]">Loading estimate…</span>
      </div>
    );
  }

  // The prototype's technician view contains work and part descriptions,
  // while financial values and quote controls belong to the office view.
  if (!showPrices) {
    return (
      <section id="job-estimate" className="job-panel job-estimate" data-testid="estimate-section">
        <div className="job-estimate-heading"><h2>Work &amp; parts</h2>{active ? <Badge tone={estimateTone(active.status)}>{ESTIMATE_STATUS_LABELS[active.status] ?? active.status}</Badge> : null}</div>
        {active ? <ItemsTable items={active.items} showMoney={false} costVisible={false} /> : <p className="job-muted-note">No estimate has been started for this job yet.</p>}
      </section>
    );
  }

  return (
    <section id="job-estimate" className="job-panel job-estimate" data-testid="estimate-section">
      <div className="job-estimate-heading">
        <div><h2>Work &amp; parts, one estimate</h2><span className="job-eyebrow">{active ? `Revision ${active.revisionNumber} · ${active.items.length} line${active.items.length === 1 ? '' : 's'}` : 'Estimate'}</span></div>
        {active ? (
          <Badge tone={estimateTone(active.status)}>{ESTIMATE_STATUS_LABELS[active.status] ?? active.status}</Badge>
        ) : null}
      </div>

      {actionError ? (
        <div
          role="alert"
          data-testid="estimate-action-error"
          className="mt-2.5 rounded-control border border-status-critical bg-[var(--status-critical-soft)] px-[14px] py-[10px] font-sans text-[12.5px] font-medium text-status-critical"
        >
          {actionError}
        </div>
      ) : null}

      {!active && !draftItems ? (
        <div className="job-estimate-empty" data-testid="estimate-empty-state">
          <div className="job-empty-line-icon" aria-hidden="true">＋</div>
          <h3>Build the work list</h3>
          <p>No estimate has been started for this job yet.</p>
          {canManage ? (
            <Button size="sm" onClick={handleStartCreate} data-testid="start-create-estimate">
              Create Estimate
            </Button>
          ) : null}
        </div>
      ) : null}

      {canManage && draftItems && !active ? (
        <div className="mt-3">
          <ItemsEditor
            items={draftItems}
            errors={itemErrors}
            costVisible={costVisible}
            onChange={updateDraftItem}
            onAdd={addDraftRow}
            onRemove={removeDraftRow}
          />
          <div className="mt-3 flex gap-2">
            <Button size="sm" onClick={handleCreate} disabled={busy === 'create'} data-testid="submit-create-estimate">
              {busy === 'create' ? <Spinner /> : 'Save Estimate'}
            </Button>
            <Button size="sm" variant="outline" onClick={cancelEditing}>
              Cancel
            </Button>
          </div>
        </div>
      ) : null}

      {active ? (
        <div className="mt-3 flex flex-col gap-3.5" data-testid={`estimate-${active.id}`}>
          {active.status === 'pending_owner_approval' ? (
            <div
              role="status"
              data-testid="pending-owner-approval-banner"
              className="rounded-control border border-status-warning bg-[var(--status-warning-soft)] px-3 py-2.5"
            >
              <div className="font-mono text-[10px] font-semibold tracking-wide text-status-warning">
                PENDING OWNER APPROVAL
              </div>
              <p className="mt-1 font-sans text-[12px] text-text-primary">
                This estimate&apos;s subtotal is above {money(approvalThreshold)} and needs the Owner to
                clear it before it can be sent.
              </p>
              {isOwner ? (
                <Button
                  size="sm"
                  className="mt-2"
                  onClick={() => handleClearOwnerApproval(active.id)}
                  disabled={busy === 'clear'}
                  data-testid="clear-owner-approval"
                >
                  {busy === 'clear' ? <Spinner /> : 'Clear Owner Approval'}
                </Button>
              ) : (
                <p className="mt-1.5 font-sans text-[11.5px] text-text-muted-2" data-testid="owner-only-notice">
                  Only the Owner can clear this.
                </p>
              )}
            </div>
          ) : null}

          {canManage && draftItems ? (
            <div>
              <ItemsEditor
                items={draftItems}
                errors={itemErrors}
                costVisible={costVisible}
                onChange={updateDraftItem}
                onAdd={addDraftRow}
                onRemove={removeDraftRow}
              />
              <div className="mt-3 flex gap-2">
                <Button
                  size="sm"
                  onClick={() => handleSaveItems(active.id)}
                  disabled={busy === 'items'}
                  data-testid="save-items"
                >
                  {busy === 'items' ? <Spinner /> : 'Save Items'}
                </Button>
                <Button size="sm" variant="outline" onClick={cancelEditing}>
                  Cancel
                </Button>
              </div>
            </div>
          ) : (
            <div>
              <ItemsTable items={active.items} costVisible={costVisible} />
              {canManage && active.status === 'draft' && toDraftItems(active.items, costVisible) !== null ? (
                <Button
                  size="sm"
                  variant="outline"
                  className="mt-2"
                  onClick={() => startEditing(toDraftItems(active.items, costVisible) ?? [])}
                  data-testid="edit-items"
                >
                  Edit Items
                </Button>
              ) : null}
            </div>
          )}

          <div className="job-estimate-totals" data-testid="estimate-totals">
            {active.subtotal != null ? (
              <div className="flex justify-between font-sans text-[12.5px] text-text-muted-1">
                <span>Subtotal</span>
                <span data-testid="estimate-subtotal">{money(active.subtotal)}</span>
              </div>
            ) : null}
            {active.discountAmount != null ? (
              <div className="flex justify-between font-sans text-[12.5px] text-text-muted-1">
                <span>Discount</span>
                <span data-testid="estimate-discount">-{money(active.discountAmount)}</span>
              </div>
            ) : null}
            {active.taxAmount != null ? (
              <div className="flex justify-between font-sans text-[12.5px] text-text-muted-1">
                <span>Tax</span>
                <span>{money(active.taxAmount)}</span>
              </div>
            ) : null}
            {active.total != null ? (
              <div className="mt-1.5 flex justify-between border-t border-border-subtle pt-1.5 font-sans text-[14px] font-semibold text-text-primary">
                <span>Total</span>
                <span data-testid="estimate-total">{money(active.total)}</span>
              </div>
            ) : null}
            {active.approvedTotal != null ? (
              <div className="job-approved-total mt-1.5" data-testid="estimate-approved-row">
                <span>Customer approved</span>
                <span data-testid="estimate-approved-total">{money(active.approvedTotal)}</span>
              </div>
            ) : null}

            {canDiscount && active.status === 'draft' ? (
              <div className="mt-3 flex items-end gap-2">
                <div className="flex-1">
                  <label htmlFor="discount-percent" className="font-mono text-[9.5px] tracking-wide text-text-muted-3">
                    DISCOUNT %
                  </label>
                  <Input
                    id="discount-percent"
                    type="number"
                    min={0}
                    max={100}
                    step="0.01"
                    value={discountPercent}
                    invalid={Boolean(discountError)}
                    onChange={(e) => {
                      setDiscountPercent(e.target.value);
                      setDiscountError(null);
                    }}
                    className="mt-1 h-8"
                    data-testid="discount-percent-input"
                  />
                </div>
                <Button
                  size="sm"
                  variant="outline"
                  disabled={busy === 'discount' || managerOverCap}
                  onClick={() => handleApplyDiscount(active.id)}
                  data-testid="apply-discount"
                >
                  {busy === 'discount' ? <Spinner /> : 'Apply'}
                </Button>
              </div>
            ) : null}
            {discountError ? (
              <FieldError message={discountError} className="mt-1.5" />
            ) : null}
            {managerOverCap ? (
              <p className="mt-1.5 font-sans text-[11px] text-status-warning" data-testid="manager-discount-cap-warning">
                Managers can apply up to {discountCap}% — an Owner is needed for more.
              </p>
            ) : null}
          </div>

          {canManage && active.status === 'draft' ? (
            <Button
              size="sm"
              onClick={() => handleSubmit(active.id)}
              disabled={busy === 'submit'}
              data-testid="submit-for-approval"
            >
              {busy === 'submit' ? <Spinner /> : 'Submit for Approval'}
            </Button>
          ) : null}

          {active.status !== 'superseded' && (canManage || active.approvedAt) ? (
            <div className="job-customer-approval" data-testid="customer-approval-section">
              <div className="font-sans text-[12.5px] font-semibold text-text-primary">Customer approval</div>
              <p className="mt-0.5 font-sans text-[11px] text-text-muted-2">
                Separate from Owner approval — records what the customer decided.
              </p>

              {active.approvedAt ? (
                <p className="mt-2 font-sans text-[12px] text-text-primary" data-testid="customer-approval-status">
                  Recorded: {ESTIMATE_STATUS_LABELS[active.status] ?? active.status} via {active.approvalMethod}
                  {active.approvedByName ? ` · ${active.approvedByName}` : ''}
                </p>
              ) : null}

              {/* A customer decision only makes sense against a "sent" estimate (P2-WP4 QA
                  gate B1 / Owner Decision #3) — not before it's been sent, not while it's
                  waiting on the Owner, and never a second time over an already-recorded
                  decision. A re-quote (Create New Revision) is how a changed decision gets
                  reflected, not silently overwriting this one. */}
              {canManage && active.status === 'sent' ? (
                <>
                <div className="mt-2.5 flex flex-wrap items-end gap-2">
                  <div>
                    <label htmlFor={decisionId} className="font-mono text-[9.5px] tracking-wide text-text-muted-3">DECISION</label>
                    <Select
                      id={decisionId}
                      className="mt-1 h-8 w-[150px]"
                      value={customerDecision}
                      onChange={(e) => setCustomerDecision(e.target.value)}
                      data-testid="customer-decision-select"
                    >
                      <option value="approved">Approved</option>
                      <option value="partially_approved">Partially Approved</option>
                      <option value="rejected">Rejected</option>
                    </Select>
                  </div>
                  <div>
                    <label htmlFor={channelId} className="font-mono text-[9.5px] tracking-wide text-text-muted-3">CHANNEL</label>
                    <Select
                      id={channelId}
                      className="mt-1 h-8 w-[130px]"
                      value={customerMethod}
                      onChange={(e) => setCustomerMethod(e.target.value)}
                      data-testid="customer-method-select"
                    >
                      {ESTIMATE_APPROVAL_METHODS.map((m) => (
                        <option key={m.value} value={m.value}>
                          {m.label}
                        </option>
                      ))}
                    </Select>
                  </div>
                  <div className="flex-1">
                    <label htmlFor={nameId} className="font-mono text-[9.5px] tracking-wide text-text-muted-3">NAME (optional)</label>
                    <Input
                      id={nameId}
                      className="mt-1 h-8"
                      value={customerName}
                      onChange={(e) => setCustomerName(e.target.value)}
                      data-testid="customer-name-input"
                    />
                  </div>
                  <Button
                    size="sm"
                    variant="outline"
                    disabled={busy === 'customer'}
                    onClick={() => handleRecordCustomerApproval(active)}
                    data-testid="record-customer-approval"
                  >
                    {busy === 'customer' ? <Spinner /> : 'Record'}
                  </Button>
                </div>
                {customerDecision === 'partially_approved' ? (
                  <fieldset className="job-partial-lines" data-testid="partial-approval-lines">
                    <legend>Lines the customer approved</legend>
                    {active.items.map((item) => (
                      <label key={item.id} className="job-partial-line">
                        <input
                          type="checkbox"
                          checked={approvedLineIds.includes(item.id)}
                          onChange={(e) => toggleApprovedLine(item.id, e.target.checked)}
                          aria-label={`Approved by the customer: ${item.description || item.type}`}
                          data-testid={`approve-line-${item.id}`}
                        />
                        <span>{item.description || item.type} × {item.quantity}</span>
                        {item.lineTotal != null ? <span>{money(item.lineTotal)}</span> : null}
                      </label>
                    ))}
                    <p className="font-sans text-[11px] text-text-muted-2">
                      Tick every line the customer agreed to. At least one line must be left unticked (declined).
                    </p>
                    {partialError ? (
                      <div role="alert" data-testid="partial-approval-error">
                        <FieldError message={partialError} className="mt-1.5" />
                      </div>
                    ) : null}
                  </fieldset>
                ) : null}
                </>
              ) : null}
            </div>
          ) : null}

          {active.status !== 'superseded' ? (
            canManage ? (
              <Button
                size="sm"
                variant="ghost"
                onClick={() => handleCreateRevision(active.id)}
                disabled={busy === 'revision'}
                data-testid="create-revision"
              >
                {busy === 'revision' ? <Spinner /> : 'Create New Revision (Re-quote)'}
              </Button>
            ) : null
          ) : (
            <p className="font-sans text-[11.5px] text-text-muted-2" data-testid="superseded-notice">
              This revision has been superseded and can no longer be changed.
            </p>
          )}
        </div>
      ) : null}

      {superseded.length > 0 ? (
        <div className="mt-4 border-t border-border-subtle pt-3" data-testid="superseded-revisions">
          <div className="font-mono text-[9.5px] tracking-wide text-text-muted-3">PRIOR REVISIONS</div>
          <div className="mt-2 flex flex-col gap-1.5">
            {superseded.map((r) => (
              <div
                key={r.id}
                className="flex items-center justify-between rounded-control border border-border-subtle bg-surface-card-item px-2.5 py-1.5"
                data-testid={`superseded-revision-${r.id}`}
              >
                <span className="font-sans text-[12px] text-text-muted-1">Revision {r.revisionNumber}</span>
                <span className="font-mono text-[11px] text-text-muted-2">{moneyOrNull(r.total, currency)}</span>
                <Badge tone="neutral">SUPERSEDED</Badge>
              </div>
            ))}
          </div>
        </div>
      ) : null}
    </section>
  );
}

function ItemsEditor({
  items,
  errors,
  costVisible,
  onChange,
  onAdd,
  onRemove,
}: {
  items: DraftEstimateItem[];
  errors: Record<string, EstimateItemErrors>;
  /** Owner and accountant see cost (the owner edits it); a manager or advisor gets an editor without the cost column. */
  costVisible: boolean;
  onChange: (index: number, patch: Partial<EstimateItemRequest>) => void;
  onAdd: () => void;
  onRemove: (index: number) => void;
}) {
  return (
    <div data-testid="items-editor" className={`job-items-editor${costVisible ? '' : ' is-cost-hidden'}`}>
      <div className="job-item-editor-labels" aria-hidden="true"><span>Type</span><span>Description</span><span>Qty</span>{costVisible ? <span>Cost</span> : null}<span>Price</span><span /></div>
      {items.map((item, index) => {
        const rowErrors = errors[item.key] ?? {};
        const line = `Line ${index + 1}`;
        const messages = [rowErrors.description, rowErrors.quantity, rowErrors.unitCost, rowErrors.unitPrice].filter(
          (message): message is string => Boolean(message),
        );
        return (
          <div key={item.key} className="job-item-editor-row">
            <Select
              aria-label={`${line} type`}
              value={item.type}
              onChange={(e) =>
                onChange(index, {
                  type: e.target.value,
                  // A part number only belongs to part lines.
                  ...(e.target.value === 'part' ? {} : { partNumber: null }),
                })
              }
              className="h-8 px-2 text-[12px]"
              data-testid={`item-type-${index}`}
            >
              {ESTIMATE_ITEM_TYPES.map((t) => (
                <option key={t.value} value={t.value}>
                  {t.label}
                </option>
              ))}
            </Select>
            <Input
              aria-label={`${line} description`}
              placeholder="Description"
              value={item.description}
              invalid={Boolean(rowErrors.description)}
              onChange={(e) => onChange(index, { description: e.target.value })}
              className="h-8"
              data-testid={`item-description-${index}`}
            />
            <Input
              aria-label={`${line} quantity`}
              type="number"
              min={0}
              step="0.01"
              placeholder="Qty"
              value={item.quantity}
              invalid={Boolean(rowErrors.quantity)}
              onChange={(e) => onChange(index, { quantity: Number(e.target.value) })}
              className="h-8"
              data-testid={`item-quantity-${index}`}
            />
            {costVisible ? (
              <Input
                aria-label={`${line} unit cost`}
                type="number"
                min={0}
                step="0.01"
                placeholder="Unit cost"
                value={item.unitCost ?? ''}
                invalid={Boolean(rowErrors.unitCost)}
                onChange={(e) => onChange(index, { unitCost: Number(e.target.value) })}
                className="h-8"
                data-testid={`item-unit-cost-${index}`}
              />
            ) : null}
            <Input
              aria-label={`${line} unit price`}
              type="number"
              min={0}
              step="0.01"
              placeholder="Unit price"
              value={item.unitPrice}
              invalid={Boolean(rowErrors.unitPrice)}
              onChange={(e) => onChange(index, { unitPrice: Number(e.target.value) })}
              className="h-8"
              data-testid={`item-unit-price-${index}`}
            />
            <button
              type="button"
              onClick={() => onRemove(index)}
              className="h-8 rounded-control border border-border text-[12px] text-text-muted-2 hover:text-status-critical"
              aria-label={`Remove ${line.toLowerCase()}`}
              data-testid={`remove-item-${index}`}
            >
              ×
            </button>
            {item.type === 'part' ? (
              <Input
                aria-label={`${line} part number`}
                placeholder="Part number (optional)"
                value={item.partNumber ?? ''}
                onChange={(e) => onChange(index, { partNumber: e.target.value })}
                className="job-item-extra h-8"
                data-testid={`item-part-number-${index}`}
              />
            ) : null}
            {messages.length > 0 ? (
              <div className="job-item-extra" data-testid={`item-errors-${index}`}>
                {messages.map((message) => (
                  <FieldError key={message} message={message} className="mt-0" />
                ))}
              </div>
            ) : null}
          </div>
        );
      })}
      <Button size="sm" variant="outline" onClick={onAdd} data-testid="add-item-row" className="self-start">
        + Add line
      </Button>
    </div>
  );
}

/** Chip text for a line's customer-approval state (the server stores "rejected"; the UI says "declined"). */
function approvalChipLabel(status: EstimateItemApprovalStatus): string {
  return status === 'rejected' ? 'declined' : status;
}

function ItemsTable({
  items,
  showMoney = true,
  costVisible = true,
}: {
  items: EstimateDto['items'];
  showMoney?: boolean;
  /** Per-line cost totals render only for roles that can see estimate cost (owner, accountant). */
  costVisible?: boolean;
}) {
  const currency = useGarageCurrency();
  const money = (n: number) => formatMoney(n, currency);
  if (items.length === 0) {
    return (
      <p className="font-sans text-[12px] text-text-muted-2" data-testid="items-empty">
        No line items yet.
      </p>
    );
  }
  return (
    <div data-testid="items-table" className="job-estimate-lines">
      {items.map((item) => (
        <div
          key={item.id}
          className={`job-estimate-line${item.approvalStatus === 'rejected' ? ' is-declined' : ''}`}
          data-testid={`estimate-line-${item.id}`}
          data-approval-status={item.approvalStatus}
        >
          <span className={`job-line-kind ${item.type === 'part' ? 'is-part' : ''}`}>{item.type}</span>
          <div className="job-line-description"><div>{item.description || item.type} × {item.quantity}</div><span>{item.partNumber || (item.type === 'part' ? 'Part' : 'Labor / service')}{showMoney && item.unitPrice != null ? ` · ${money(item.unitPrice)} each` : ''}</span></div>
          <span
            className={`job-line-status${item.approvalStatus === 'approved' ? ' is-approved' : item.approvalStatus === 'rejected' ? ' is-declined' : ''}`}
            data-testid={`estimate-line-status-${item.id}`}
          >
            {approvalChipLabel(item.approvalStatus)}
          </span>
          {showMoney && item.lineTotal != null ? (
            <div className="job-line-prices">
              {costVisible && item.unitCost === 0 ? <span className="job-cost-not-set" data-testid={`cost-not-set-${item.id}`}>Cost not set</span> : null}
              {costVisible && item.lineCostTotal != null ? <span data-testid={`estimate-line-cost-${item.id}`}>{money(item.lineCostTotal)}</span> : null}
              <strong>{money(item.lineTotal)}</strong>
            </div>
          ) : null}
        </div>
      ))}
    </div>
  );
}
