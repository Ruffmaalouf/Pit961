import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { RepairTasksSection } from '@/features/repairTasks/RepairTasksSection';
import { makeUser, signInAs } from '@/lib/test-utils';
import { ApiError } from '@/services/apiClient';
import { resetAuthStore } from '@/stores/authStore';
import { useGarageStore } from '@/stores/garageStore';
import type { RepairTaskDto } from '@/types/api';

vi.mock('@/features/repairTasks/api', () => ({
  listRepairTasksByJob: vi.fn(),
  createRepairTask: vi.fn(),
  updateRepairTask: vi.fn(),
  transitionRepairTaskStatus: vi.fn(),
}));

import * as repairTasksApi from '@/features/repairTasks/api';

const mockedList = vi.mocked(repairTasksApi.listRepairTasksByJob);
const mockedCreate = vi.mocked(repairTasksApi.createRepairTask);
const mockedUpdate = vi.mocked(repairTasksApi.updateRepairTask);
const mockedTransition = vi.mocked(repairTasksApi.transitionRepairTaskStatus);

/** signInAs() uses makeUser()'s id, so this is "the signed-in user". */
const ME = makeUser().id;
const OTHER_MECHANIC = 'm-other';
const MECHANICS = [
  { id: ME, name: 'Ahmed Hassan' },
  { id: OTHER_MECHANIC, name: 'Hassan Ali' },
];

function makeTask(overrides: Partial<RepairTaskDto> = {}): RepairTaskDto {
  return {
    id: 't-1',
    jobId: 'j-1',
    name: 'Replace front pads',
    description: null,
    assignedMechanicId: ME,
    status: 'pending',
    outsourced: false,
    outsourceSupplier: null,
    outsourceCost: null,
    outsourceBilled: null,
    startedAt: null,
    completedAt: null,
    sortOrder: 0,
    createdAt: '2026-01-01T09:00:00.000Z',
    updatedAt: '2026-01-01T09:00:00.000Z',
    ...overrides,
  };
}

function renderSection(props: Partial<Parameters<typeof RepairTasksSection>[0]> = {}) {
  return render(
    <RepairTasksSection jobId="j-1" jobStatus="in_progress" mechanics={MECHANICS} {...props} />,
  );
}

beforeEach(() => {
  signInAs('manager');
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
  resetAuthStore('unauthenticated');
  useGarageStore.getState().reset();
});

describe('RepairTasksSection — states', () => {
  it('shows a loading state, then the tasks with technician name and status', async () => {
    let resolve: (tasks: RepairTaskDto[]) => void = () => {};
    mockedList.mockReturnValue(new Promise((r) => { resolve = r; }));
    renderSection();

    expect(screen.getByTestId('repair-tasks-loading')).toBeInTheDocument();
    resolve([makeTask({ startedAt: '2026-01-01T10:00:00.000Z', status: 'in_progress' })]);

    expect(await screen.findByTestId('task-t-1')).toHaveTextContent('Replace front pads');
    expect(screen.getByTestId('task-technician-t-1')).toHaveTextContent('Ahmed Hassan');
    expect(screen.getByTestId('task-status-t-1')).toHaveTextContent('In progress');
    expect(screen.getByTestId('task-t-1')).toHaveTextContent(/Started/);
    expect(mockedList).toHaveBeenCalledWith('j-1');
  });

  it('shows an error with retry, and recovers', async () => {
    mockedList.mockRejectedValueOnce(new ApiError({ status: 500, title: 'Tasks are down.' }));
    renderSection();

    expect(await screen.findByTestId('repair-tasks-error')).toHaveTextContent('Tasks are down.');
    mockedList.mockResolvedValueOnce([makeTask()]);
    await userEvent.click(screen.getByRole('button', { name: /try again/i }));

    expect(await screen.findByTestId('task-t-1')).toBeInTheDocument();
    expect(screen.queryByTestId('repair-tasks-error')).toBeNull();
  });

  it('shows the empty state with an add action for a manager', async () => {
    mockedList.mockResolvedValue([]);
    renderSection();
    expect(await screen.findByTestId('repair-tasks-empty')).toBeInTheDocument();
    expect(screen.getByTestId('add-task-button')).toBeInTheDocument();
  });

  it('shows the empty state without an add action for an advisor', async () => {
    signInAs('advisor');
    mockedList.mockResolvedValue([]);
    renderSection();
    expect(await screen.findByTestId('repair-tasks-empty')).toBeInTheDocument();
    expect(screen.queryByTestId('add-task-button')).toBeNull();
  });

  it.each(['checked_in', 'estimate_pending', 'awaiting_approval'])(
    'is locked (no add, no actions) while the job is %s',
    async (jobStatus) => {
      mockedList.mockResolvedValue([makeTask()]);
      renderSection({ jobStatus });
      expect(await screen.findByTestId('repair-tasks-locked')).toHaveTextContent('Tasks unlock once the job is approved');
      expect(await screen.findByTestId('task-t-1')).toBeInTheDocument();
      expect(screen.queryByTestId('add-task-button')).toBeNull();
      expect(screen.queryByTestId(/^task-action-/)).toBeNull();
      expect(screen.queryByTestId(/^edit-task-/)).toBeNull();
    },
  );

  it('explains that a cancelled job is no longer active', async () => {
    mockedList.mockResolvedValue([]);
    renderSection({ jobStatus: 'cancelled' });
    expect(await screen.findByTestId('repair-tasks-locked')).toHaveTextContent('This job is no longer active');
    expect(screen.queryByTestId('repair-tasks-empty')).toBeNull();
  });

  it.each(['approved', 'in_progress', 'completed'])('is unlocked while the job is %s', async (jobStatus) => {
    mockedList.mockResolvedValue([]);
    renderSection({ jobStatus });
    expect(await screen.findByTestId('add-task-button')).toBeInTheDocument();
    expect(screen.queryByTestId('repair-tasks-locked')).toBeNull();
  });
});

describe('RepairTasksSection — role matrix', () => {
  it.each(['owner', 'manager'])('%s can start, edit and cancel any task, including another mechanic’s', async (role) => {
    signInAs(role);
    mockedList.mockResolvedValue([makeTask({ assignedMechanicId: OTHER_MECHANIC })]);
    renderSection();
    await screen.findByTestId('task-t-1');
    expect(screen.getByTestId('task-action-t-1-in_progress')).toHaveTextContent('Start');
    expect(screen.getByTestId('task-action-t-1-cancelled')).toBeInTheDocument();
    expect(screen.getByTestId('edit-task-t-1')).toBeInTheDocument();
  });

  it('a mechanic can start their own task but never cancel or edit it', async () => {
    signInAs('mechanic');
    mockedList.mockResolvedValue([makeTask({ assignedMechanicId: ME })]);
    renderSection();
    await screen.findByTestId('task-t-1');
    expect(screen.getByTestId('task-action-t-1-in_progress')).toBeInTheDocument();
    expect(screen.queryByTestId('task-action-t-1-cancelled')).toBeNull();
    expect(screen.queryByTestId('edit-task-t-1')).toBeNull();
    expect(screen.queryByTestId('add-task-button')).toBeNull();
    expect(screen.getByTestId('task-technician-t-1')).toHaveTextContent('(you)');
  });

  it('a mechanic gets no actions on a task assigned to someone else, or unassigned', async () => {
    signInAs('mechanic');
    mockedList.mockResolvedValue([
      makeTask({ id: 't-1', assignedMechanicId: OTHER_MECHANIC, status: 'in_progress' }),
      makeTask({ id: 't-2', assignedMechanicId: null, sortOrder: 1 }),
    ]);
    renderSection();
    await screen.findByTestId('task-t-2');
    expect(screen.queryByTestId(/^task-action-/)).toBeNull();
    expect(screen.getByTestId('task-technician-t-2')).toHaveTextContent('Unassigned');
  });

  it.each(['advisor', 'accountant'])('%s sees tasks read-only', async (role) => {
    signInAs(role);
    mockedList.mockResolvedValue([makeTask({ status: 'in_progress' })]);
    renderSection();
    await screen.findByTestId('task-t-1');
    expect(screen.queryByTestId(/^task-action-/)).toBeNull();
    expect(screen.queryByTestId(/^edit-task-/)).toBeNull();
    expect(screen.queryByTestId('add-task-button')).toBeNull();
  });

  it('never shows outsource money to a mechanic; shows the cost to a manager and accountant only', async () => {
    const task = makeTask({ outsourced: true, outsourceSupplier: 'Bodyshop Co', outsourceCost: 120 });
    mockedList.mockResolvedValue([task]);

    signInAs('mechanic');
    renderSection();
    expect(await screen.findByTestId('task-outsource-t-1')).toHaveTextContent('Bodyshop Co');
    expect(screen.queryByTestId('task-outsource-cost-t-1')).toBeNull();
    expect(screen.getByTestId('repair-tasks-section').textContent).not.toMatch(/\$/);
    cleanup();

    signInAs('advisor');
    renderSection();
    await screen.findByTestId('task-outsource-t-1');
    expect(screen.queryByTestId('task-outsource-cost-t-1')).toBeNull();
    cleanup();

    for (const role of ['manager', 'accountant']) {
      signInAs(role);
      renderSection();
      expect(await screen.findByTestId('task-outsource-cost-t-1')).toHaveTextContent('$120.00');
      cleanup();
    }
  });
});

describe('RepairTasksSection — transitions', () => {
  it.each([
    ['pending', 'in_progress', 'Start', 'In progress'],
    ['in_progress', 'paused', 'Pause', 'Paused'],
    ['paused', 'in_progress', 'Resume', 'In progress'],
    ['in_progress', 'completed', 'Complete', 'Done'],
  ])('from %s, "%s" calls the API and replaces the row from the response', async (from, target, label, newLabel) => {
    signInAs('mechanic');
    mockedList.mockResolvedValue([makeTask({ status: from })]);
    mockedTransition.mockResolvedValue(makeTask({ status: target, startedAt: '2026-01-01T10:00:00.000Z' }));
    renderSection();

    const button = await screen.findByTestId(`task-action-t-1-${target}`);
    expect(button).toHaveTextContent(label);
    await userEvent.click(button);

    expect(mockedTransition).toHaveBeenCalledWith('t-1', { targetStatus: target });
    await waitFor(() => expect(screen.getByTestId('task-status-t-1')).toHaveTextContent(newLabel));
    expect(screen.getByTestId('repair-tasks-announcer')).toHaveTextContent(`Replace front pads: ${newLabel}`);
    expect(mockedList).toHaveBeenCalledTimes(1);
  });

  it('only offers the server’s legal moves: none for a completed task', async () => {
    mockedList.mockResolvedValue([makeTask({ status: 'completed' })]);
    renderSection();
    await screen.findByTestId('task-t-1');
    expect(screen.queryByTestId(/^task-action-t-1-/)).toBeNull();
  });

  it('cancels only after confirmation', async () => {
    mockedList.mockResolvedValue([makeTask()]);
    mockedTransition.mockResolvedValue(makeTask({ status: 'cancelled' }));
    renderSection();

    await userEvent.click(await screen.findByTestId('task-action-t-1-cancelled'));
    const dialog = await screen.findByRole('dialog');
    expect(mockedTransition).not.toHaveBeenCalled();

    await userEvent.click(within(dialog).getByRole('button', { name: 'Keep task' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(mockedTransition).not.toHaveBeenCalled();

    await userEvent.click(screen.getByTestId('task-action-t-1-cancelled'));
    await userEvent.click(await screen.findByTestId('confirm-cancel-task'));
    await waitFor(() => expect(mockedTransition).toHaveBeenCalledWith('t-1', { targetStatus: 'cancelled' }));
    await waitFor(() => expect(screen.getByTestId('task-status-t-1')).toHaveTextContent('Cancelled'));
  });

  it('on a 409 says someone else changed it, reloads, and tells the page', async () => {
    const onConflict = vi.fn();
    mockedList
      .mockResolvedValueOnce([makeTask()])
      .mockResolvedValueOnce([makeTask({ status: 'in_progress' })]);
    mockedTransition.mockRejectedValue(new ApiError({ status: 409, title: 'Conflict' }));
    renderSection({ onConflict });

    await userEvent.click(await screen.findByTestId('task-action-t-1-in_progress'));

    expect(await screen.findByTestId('repair-tasks-notice')).toHaveTextContent(
      'This task was updated by someone else. Refreshing…',
    );
    await waitFor(() => expect(mockedList).toHaveBeenCalledTimes(2));
    await waitFor(() => expect(screen.getByTestId('task-status-t-1')).toHaveTextContent('In progress'));
    expect(onConflict).toHaveBeenCalledTimes(1);
  });

  it.each([
    [403, 'You can only change tasks assigned to you.'],
    [400, 'Invalid repair task status transition.'],
  ])('surfaces a %s title in the section banner and leaves the row unchanged', async (status, title) => {
    mockedList.mockResolvedValue([makeTask()]);
    mockedTransition.mockRejectedValue(new ApiError({ status, title }));
    renderSection();

    await userEvent.click(await screen.findByTestId('task-action-t-1-in_progress'));
    expect(await screen.findByTestId('repair-tasks-action-error')).toHaveTextContent(title);
    expect(screen.getByTestId('task-status-t-1')).toHaveTextContent('Not started');
    expect(mockedList).toHaveBeenCalledTimes(1);
  });
});

describe('RepairTasksSection — add / edit', () => {
  it('adds a task assigned to a technician and appends the server row', async () => {
    mockedList.mockResolvedValue([makeTask({ sortOrder: 4 })]);
    mockedCreate.mockResolvedValue(
      makeTask({ id: 't-2', name: 'Bleed brakes', assignedMechanicId: OTHER_MECHANIC, sortOrder: 5 }),
    );
    renderSection();

    await userEvent.click(await screen.findByTestId('add-task-button'));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByTestId('task-name-input'), '  Bleed brakes ');
    await userEvent.selectOptions(within(dialog).getByTestId('task-mechanic-select'), OTHER_MECHANIC);
    await userEvent.click(within(dialog).getByTestId('task-form-submit'));

    await waitFor(() =>
      expect(mockedCreate).toHaveBeenCalledWith({
        jobId: 'j-1',
        name: 'Bleed brakes',
        description: null,
        assignedMechanicId: OTHER_MECHANIC,
        outsourced: false,
        outsourceSupplier: null,
        outsourceCost: null,
        sortOrder: 5,
      }),
    );
    expect(await screen.findByTestId('task-t-2')).toHaveTextContent('Hassan Ali');
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('requires a name and a non-negative outsource cost before calling the API', async () => {
    mockedList.mockResolvedValue([]);
    renderSection();
    await userEvent.click(await screen.findByTestId('add-task-button'));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByTestId('task-outsourced-checkbox'));
    await userEvent.type(within(dialog).getByTestId('task-outsource-cost-input'), '-5');
    await userEvent.click(within(dialog).getByTestId('task-form-submit'));

    expect(await within(dialog).findByText('Enter a task name.')).toBeInTheDocument();
    expect(within(dialog).getByText('Enter a cost of zero or more.')).toBeInTheDocument();
    expect(mockedCreate).not.toHaveBeenCalled();
  });

  it('allows "Unassigned" (null) and shows the server title in the form on a 400', async () => {
    mockedList.mockResolvedValue([]);
    mockedCreate.mockRejectedValue(
      new ApiError({ status: 400, title: 'Assigned mechanic must be an active mechanic in this garage.' }),
    );
    renderSection();
    await userEvent.click(await screen.findByTestId('add-task-button'));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByTestId('task-name-input'), 'Diagnose noise');
    await userEvent.click(within(dialog).getByTestId('task-form-submit'));

    await waitFor(() => expect(mockedCreate).toHaveBeenCalled());
    expect(mockedCreate.mock.calls[0][0].assignedMechanicId).toBeNull();
    expect(await within(dialog).findByTestId('form-error-banner')).toHaveTextContent(
      'Assigned mechanic must be an active mechanic in this garage.',
    );
  });

  it('edits a task sending every field, keeping its sort order, and replaces the row', async () => {
    const task = makeTask({
      description: 'Both sides',
      outsourced: true,
      outsourceSupplier: 'Bodyshop Co',
      outsourceCost: 80,
      sortOrder: 3,
    });
    mockedList.mockResolvedValue([task]);
    mockedUpdate.mockResolvedValue({ ...task, name: 'Replace front pads and discs' });
    renderSection();

    await userEvent.click(await screen.findByTestId('edit-task-t-1'));
    const dialog = await screen.findByRole('dialog');
    const name = within(dialog).getByTestId('task-name-input');
    await userEvent.type(name, ' and discs');
    await userEvent.click(within(dialog).getByTestId('task-form-submit'));

    await waitFor(() =>
      expect(mockedUpdate).toHaveBeenCalledWith('t-1', {
        name: 'Replace front pads and discs',
        description: 'Both sides',
        assignedMechanicId: ME,
        outsourced: true,
        outsourceSupplier: 'Bodyshop Co',
        outsourceCost: 80,
        sortOrder: 3,
      }),
    );
    expect(await screen.findByText('Replace front pads and discs')).toBeInTheDocument();
  });

  it('keeps the form usable, unassigned, when technicians could not be loaded', async () => {
    mockedList.mockResolvedValue([]);
    renderSection({ mechanics: null, mechanicsError: 'Team service down.' });
    await userEvent.click(await screen.findByTestId('add-task-button'));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByTestId('task-mechanics-error')).toHaveTextContent('Team service down.');
    expect(within(dialog).getByTestId('task-mechanic-select')).toHaveValue('');
  });

  it('keeps the form open with the typed input and shows the message on a concurrency 409 (R6)', async () => {
    const onConflict = vi.fn();
    mockedList.mockResolvedValue([makeTask()]);
    mockedUpdate.mockRejectedValue(new ApiError({ status: 409, title: 'Conflict' }));
    renderSection({ onConflict });

    await userEvent.click(await screen.findByTestId('edit-task-t-1'));
    const dialog = await screen.findByRole('dialog');
    const nameInput = within(dialog).getByTestId('task-name-input');
    await userEvent.clear(nameInput);
    await userEvent.type(nameInput, 'Typed task name');
    await userEvent.click(within(dialog).getByTestId('task-form-submit'));

    expect(await within(dialog).findByTestId('form-error-banner')).toHaveTextContent(/updated by someone else/);
    expect(screen.getByRole('dialog')).toBeInTheDocument();
    expect(within(screen.getByRole('dialog')).getByTestId('task-name-input')).toHaveValue('Typed task name');
    // The list and the job still refresh behind the open form.
    await waitFor(() => expect(mockedList).toHaveBeenCalledTimes(2));
    expect(onConflict).toHaveBeenCalled();
  });

  it('names an assigned technician missing from the active list from the job DTO (R7), else the generic label', async () => {
    mockedList.mockResolvedValue([makeTask({ assignedMechanicId: 'gone-1' }), makeTask({ id: 't-2', assignedMechanicId: 'gone-2' })]);
    renderSection({ knownMechanicNames: { 'gone-1': 'Rami Haddad' } });
    expect(await screen.findByTestId('task-technician-t-1')).toHaveTextContent('Rami Haddad');
    expect(screen.getByTestId('task-technician-t-2')).toHaveTextContent('Assigned technician');
  });
});

describe('RepairTasksSection — server-redacted money', () => {
  it.each(['mechanic', 'advisor'])('%s payload (outsourceCost null, outsourceBilled null) renders without money', async (role) => {
    signInAs(role);
    mockedList.mockResolvedValue([
      makeTask({ outsourced: true, outsourceSupplier: 'Bodyshop Co', outsourceCost: null, outsourceBilled: null }),
    ]);
    renderSection();
    expect(await screen.findByTestId('task-outsource-t-1')).toHaveTextContent('Bodyshop Co');
    expect(screen.queryByTestId('task-outsource-cost-t-1')).toBeNull();
    expect(screen.getByTestId('repair-tasks-section').textContent).not.toMatch(/NaN|\$/);
  });
});

describe('RepairTasksSection — invoiced and closed jobs', () => {
  it.each(['invoiced', 'closed'])('is read-only on a %s job: no add, edit, transition or cancel, with a locked note', async (jobStatus) => {
    mockedList.mockResolvedValue([makeTask({ status: 'in_progress' }), makeTask({ id: 't-2', status: 'pending' })]);
    renderSection({ jobStatus });

    expect(await screen.findByTestId('task-t-1')).toBeInTheDocument();
    expect(screen.getByTestId('repair-tasks-invoiced-note')).toHaveTextContent(
      'This job has been invoiced — tasks and parts are locked',
    );
    expect(screen.queryByTestId('add-task-button')).toBeNull();
    expect(screen.queryByTestId(/^task-action-/)).toBeNull();
    expect(screen.queryByTestId(/^edit-task-/)).toBeNull();
  });

  it('hides Edit on completed and cancelled tasks of an active job', async () => {
    mockedList.mockResolvedValue([
      makeTask({ id: 't-1', status: 'completed' }),
      makeTask({ id: 't-2', status: 'cancelled' }),
      makeTask({ id: 't-3', status: 'pending' }),
    ]);
    renderSection();
    await screen.findByTestId('task-t-3');
    expect(screen.queryByTestId('edit-task-t-1')).toBeNull();
    expect(screen.queryByTestId('edit-task-t-2')).toBeNull();
    expect(screen.getByTestId('edit-task-t-3')).toBeInTheDocument();
  });
});

describe('RepairTasksSection — job coupling', () => {
  it('tells the page after a task is started, and not after other transitions', async () => {
    const onTaskStarted = vi.fn();
    mockedList.mockResolvedValue([makeTask()]);
    mockedTransition.mockResolvedValueOnce(makeTask({ status: 'in_progress' }));
    mockedTransition.mockResolvedValueOnce(makeTask({ status: 'paused' }));
    renderSection({ onTaskStarted });

    await userEvent.click(await screen.findByTestId('task-action-t-1-in_progress'));
    await waitFor(() => expect(onTaskStarted).toHaveBeenCalledTimes(1));
    await userEvent.click(await screen.findByTestId('task-action-t-1-paused'));
    await waitFor(() => expect(screen.getByTestId('task-status-t-1')).toHaveTextContent('Paused'));
    expect(onTaskStarted).toHaveBeenCalledTimes(1);
  });

  it('does not tell the page when the start was rejected', async () => {
    const onTaskStarted = vi.fn();
    mockedList.mockResolvedValue([makeTask()]);
    mockedTransition.mockRejectedValue(new ApiError({ status: 400, title: 'Invalid repair task status transition.' }));
    renderSection({ onTaskStarted });
    await userEvent.click(await screen.findByTestId('task-action-t-1-in_progress'));
    await screen.findByTestId('repair-tasks-action-error');
    expect(onTaskStarted).not.toHaveBeenCalled();
  });

  it('reports how many tasks are open (pending, in progress or paused)', async () => {
    const onOpenTaskCountChange = vi.fn();
    mockedList.mockResolvedValue([
      makeTask({ id: 't-1', status: 'pending' }),
      makeTask({ id: 't-2', status: 'in_progress' }),
      makeTask({ id: 't-3', status: 'paused' }),
      makeTask({ id: 't-4', status: 'completed' }),
      makeTask({ id: 't-5', status: 'cancelled' }),
    ]);
    renderSection({ onOpenTaskCountChange });
    await screen.findByTestId('task-t-1');
    expect(onOpenTaskCountChange).toHaveBeenCalledWith(null);
    expect(onOpenTaskCountChange).toHaveBeenLastCalledWith(3);

    mockedTransition.mockResolvedValue(makeTask({ id: 't-1', status: 'cancelled' }));
    await userEvent.click(screen.getByTestId('task-action-t-1-cancelled'));
    await userEvent.click(await screen.findByTestId('confirm-cancel-task'));
    await waitFor(() => expect(onOpenTaskCountChange).toHaveBeenLastCalledWith(2));
  });
});

describe('RepairTasksSection — 409 wording', () => {
  it('shows a business 409 message verbatim (not "updated by someone else") and still reloads', async () => {
    const onConflict = vi.fn();
    const message = 'This job has been invoiced, so its tasks and parts can no longer be changed.';
    mockedList.mockResolvedValue([makeTask()]);
    mockedTransition.mockRejectedValue(new ApiError({ status: 409, title: message }));
    renderSection({ onConflict });

    await userEvent.click(await screen.findByTestId('task-action-t-1-in_progress'));
    const notice = await screen.findByTestId('repair-tasks-notice');
    expect(notice).toHaveTextContent(message);
    expect(notice).not.toHaveTextContent(/someone else/i);
    await waitFor(() => expect(mockedList).toHaveBeenCalledTimes(2));
    expect(onConflict).toHaveBeenCalledTimes(1);
  });

  it('uses the generic wording when the server says the task was updated by someone else', async () => {
    mockedList.mockResolvedValue([makeTask()]);
    mockedTransition.mockRejectedValue(
      new ApiError({ status: 409, title: 'This repair task was updated by someone else. Please refresh and try again.' }),
    );
    renderSection();
    await userEvent.click(await screen.findByTestId('task-action-t-1-in_progress'));
    expect(await screen.findByTestId('repair-tasks-notice')).toHaveTextContent('This task was updated by someone else. Refreshing…');
  });

  it('keeps the form open with the server message on a business 409 from save, and asks the page to refresh', async () => {
    const onConflict = vi.fn();
    const message = 'A completed or cancelled task can no longer be edited.';
    mockedList.mockResolvedValue([makeTask()]);
    mockedUpdate.mockRejectedValue(new ApiError({ status: 409, title: message }));
    renderSection({ onConflict });

    await userEvent.click(await screen.findByTestId('edit-task-t-1'));
    await userEvent.click(await screen.findByRole('button', { name: /save/i }));
    expect(await screen.findByTestId('task-form')).toHaveTextContent(message);
    expect(screen.getByRole('dialog')).toBeInTheDocument();
    await waitFor(() => expect(onConflict).toHaveBeenCalledTimes(1));
  });
});

describe('RepairTasksSection — cancel dialog failure', () => {
  it('keeps the confirmation open and shows the server error inside it', async () => {
    mockedList.mockResolvedValue([makeTask()]);
    mockedTransition.mockRejectedValueOnce(new ApiError({ status: 403, title: 'Only a manager can cancel tasks.' }));
    renderSection();

    await userEvent.click(await screen.findByTestId('task-action-t-1-cancelled'));
    await userEvent.click(await screen.findByTestId('confirm-cancel-task'));

    const failure = await screen.findByTestId('cancel-task-error');
    expect(failure).toHaveTextContent('Only a manager can cancel tasks.');
    expect(screen.getByRole('dialog')).toContainElement(failure);
    expect(screen.queryByTestId('repair-tasks-action-error')).toBeNull();

    // Retry from the same dialog succeeds and closes it.
    mockedTransition.mockResolvedValueOnce(makeTask({ status: 'cancelled' }));
    await userEvent.click(screen.getByTestId('confirm-cancel-task'));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(screen.getByTestId('task-status-t-1')).toHaveTextContent('Cancelled');
  });

  it('keeps the dialog open and shows a business 409 verbatim', async () => {
    const message = 'This job has been invoiced, so its tasks and parts can no longer be changed.';
    mockedList.mockResolvedValue([makeTask()]);
    mockedTransition.mockRejectedValue(new ApiError({ status: 409, title: message }));
    renderSection();
    await userEvent.click(await screen.findByTestId('task-action-t-1-cancelled'));
    await userEvent.click(await screen.findByTestId('confirm-cancel-task'));
    expect(await screen.findByTestId('cancel-task-error')).toHaveTextContent(message);
    expect(screen.getByRole('dialog')).toBeInTheDocument();
  });
});

describe('RepairTasksSection — garage currency', () => {
  it('formats the outsource cost in the garage currency', async () => {
    useGarageStore.getState().setProfile({ name: 'G', currency: 'EUR', timezone: 'Europe/Paris', discountLimitPercent: 15, estimateApprovalThreshold: 500 });
    mockedList.mockResolvedValue([makeTask({ outsourced: true, outsourceSupplier: 'Bodyshop', outsourceCost: 120 })]);
    renderSection();
    expect(await screen.findByTestId('task-outsource-cost-t-1')).toHaveTextContent('€120.00');
  });

  it('falls back to USD before the profile has loaded', async () => {
    mockedList.mockResolvedValue([makeTask({ outsourced: true, outsourceSupplier: 'Bodyshop', outsourceCost: 120 })]);
    renderSection();
    expect(await screen.findByTestId('task-outsource-cost-t-1')).toHaveTextContent('$120.00');
  });
});
