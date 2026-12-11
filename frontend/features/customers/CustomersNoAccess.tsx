import { Link } from 'react-router-dom';

/**
 * Shown to a role the permission matrix gives no customer access (technicians,
 * D4) — no request is made. They name a job's customer by the first name the job
 * itself carries; contact details stay with the office team.
 */
export function CustomersNoAccess({ testId }: { testId: string }) {
  return (
    <div className="customer-page">
      <div className="customer-state" data-testid={testId} role="status">
        <strong>You don&apos;t have access to customer records</strong>
        <p>Customer details are visible to the office team. Open a job to see what you need to work on it.</p>
        <Link to="/floor">Back to floor</Link>
      </div>
    </div>
  );
}
