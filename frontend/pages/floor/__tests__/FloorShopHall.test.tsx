import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, describe, expect, it } from 'vitest';
import { FloorShopHall, isPastPromise, type FloorJob } from '../FloorShopHall';

const now = new Date('2026-09-07T12:00:00Z');
function job(index = 1): FloorJob {
  return {
    jobId: `job-${index}`, jobNumber: `J-${String(index).padStart(6, '0')}`,
    customerDisplayName: 'John Smith', vehicleDisplay: '2011 BMW 328i — A12345',
    primaryMechanicId: null, primaryMechanicName: null,
    checkedInAt: '2026-09-07T08:00:00Z', promisedAt: '2026-09-07T11:00:00Z',
    customerWaiting: false, overnight: false, isWarrantyReturn: false,
    statusUpdatedAt: '2026-09-07T10:00:00Z', status: 'in_progress',
  };
}
afterEach(cleanup);

describe('prototype shop hall with real board data', () => {
  it('reads the API vehicle display and links to the actual job without inventing bay progress', () => {
    render(<MemoryRouter><FloorShopHall jobs={[job()]} now={now} loading={false} /></MemoryRouter>);
    expect(screen.getByRole('button', { name: /J-000001:/ })).toBeInTheDocument();
    expect(screen.getByRole('link', { name: /View job/ })).toHaveAttribute('href', '/jobs/job-1');
    expect(screen.getByText(/PHYSICAL BAYS NOT ASSIGNED/)).toBeInTheDocument();
    expect(screen.queryByText(/\d+%/)).toBeNull();
  });

  it('makes jobs beyond the three visual positions reachable', async () => {
    render(<MemoryRouter><FloorShopHall jobs={Array.from({ length: 9 }, (_, index) => job(index + 1))} now={now} loading={false} /></MemoryRouter>);
    expect(screen.getAllByRole('button', { name: /^J-00000/ })).toHaveLength(3);
    expect(screen.queryByRole('button', { name: /J-000009:/ })).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Next job positions' }));
    await userEvent.click(screen.getByRole('button', { name: 'Next job positions' }));
    expect(screen.getAllByRole('link')).toHaveLength(1);
    await userEvent.click(screen.getByRole('button', { name: /J-000009:/ }));
    expect(screen.getByRole('link', { name: /View job/ })).toHaveAttribute('href', '/jobs/job-9');
    expect(screen.getByRole('button', { name: 'Next job positions' })).toBeDisabled();
  });

  it('shows an empty hall without example vehicles', () => {
    render(<MemoryRouter><FloorShopHall jobs={[]} now={now} loading={false} /></MemoryRouter>);
    expect(screen.queryAllByRole('link')).toHaveLength(0);
    expect(screen.getAllByText('NO JOB ASSIGNED')).toHaveLength(3);
  });

  it('only marks unfinished jobs with elapsed promises as late', () => {
    expect(isPastPromise(job(), now)).toBe(true);
    for (const status of ['completed', 'invoiced', 'closed']) {
      expect(isPastPromise({ ...job(), status }, now)).toBe(false);
    }
    expect(isPastPromise({ ...job(), promisedAt: null }, now)).toBe(false);
    expect(isPastPromise({ ...job(), promisedAt: '2026-09-07T13:00:00Z' }, now)).toBe(false);
  });

  it('clears a selected job when fresh board data removes it', async () => {
    const view = render(<MemoryRouter><FloorShopHall jobs={[job(1), job(2)]} now={now} loading={false} /></MemoryRouter>);
    await userEvent.click(screen.getByRole('button', { name: /J-000002:/ }));
    expect(screen.getByRole('link', { name: /View job/ })).toHaveAttribute('href', '/jobs/job-2');
    view.rerender(<MemoryRouter><FloorShopHall jobs={[job(1)]} now={now} loading={false} /></MemoryRouter>);
    expect(screen.getByRole('link', { name: /View job/ })).toHaveAttribute('href', '/jobs/job-1');
    view.rerender(<MemoryRouter><FloorShopHall jobs={[]} now={now} loading={false} /></MemoryRouter>);
    expect(screen.queryByRole('link', { name: /View job/ })).toBeNull();
  });

  it('raises only occupied lifts and lowers them when jobs leave', () => {
    const view = render(<MemoryRouter><FloorShopHall jobs={[job(1)]} now={now} loading={false} /></MemoryRouter>);
    expect(screen.getByTestId('hall-lift-0')).toHaveAttribute('data-state', 'raised');
    expect(screen.getByTestId('hall-lift-0').querySelector('img')).not.toBeNull();
    expect(screen.getByTestId('hall-lift-1')).toHaveAttribute('data-state', 'lowered');
    expect(screen.getByTestId('hall-lift-1').querySelector('img')).toBeNull();
    view.rerender(<MemoryRouter><FloorShopHall jobs={[]} now={now} loading={false} /></MemoryRouter>);
    expect(screen.getByTestId('hall-lift-0')).toHaveAttribute('data-state', 'lowered');
  });

  it('selects a job by clicking the vehicle itself', async () => {
    render(<MemoryRouter><FloorShopHall jobs={[job(1), job(2)]} now={now} loading={false} /></MemoryRouter>);
    await userEvent.click(screen.getByRole('button', {name:'Inspect vehicle for J-000002'}));
    expect(screen.getByRole('link', {name:/View job/})).toHaveAttribute('href', '/jobs/job-2');
  });

  it('previews raised lifts explicitly without fabricating job links', async () => {
    render(<MemoryRouter><FloorShopHall jobs={[]} now={now} loading={false} /></MemoryRouter>);
    await userEvent.click(screen.getByRole('button', {name:'Preview occupied lifts'}));
    expect(screen.getByText('VISUAL PREVIEW · NOT LIVE OCCUPANCY')).toBeInTheDocument();
    for (let index = 0; index < 3; index++) expect(screen.getByTestId(`hall-lift-${index}`)).toHaveAttribute('data-state','raised');
    expect(screen.queryByRole('link')).toBeNull();
    await userEvent.click(screen.getByRole('button', {name:'Return to live floor'}));
    for (let index = 0; index < 3; index++) expect(screen.getByTestId(`hall-lift-${index}`)).toHaveAttribute('data-state','lowered');
  });
});
