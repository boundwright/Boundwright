using Microsoft.EntityFrameworkCore;

namespace Boundwright.ControlPlane.Persistence;

/// <summary>
/// The row locks a Control Plane write takes before it decides from a row. One home for the
/// <c>SELECT … FOR UPDATE</c> that EF Core cannot express, so every writer locks the same way.
/// </summary>
/// <remarks>
/// The lease-scoped locks have one required order — the run first, then its lease — so a pull, an
/// acknowledgement, a heartbeat, and a release cannot lock in opposite directions and deadlock.
/// SPEC §11.3, ADR-0021.
/// </remarks>
internal static class RowLocks
{
    public static async Task<AgentRunRecord?> LockRunAsync(
        ControlPlaneDbContext db,
        long runId,
        CancellationToken cancellationToken)
    {
        var rows = await db.AgentRuns
            .FromSql($"""SELECT * FROM control_plane.agent_runs WHERE "RunId" = {runId} FOR UPDATE""")
            .ToListAsync(cancellationToken);

        return rows.Count == 0 ? null : rows[0];
    }

    public static async Task<LeaseRecord?> LockLeaseAsync(
        ControlPlaneDbContext db,
        long leaseId,
        CancellationToken cancellationToken)
    {
        var rows = await db.Leases
            .FromSql($"""SELECT * FROM control_plane.leases WHERE "LeaseId" = {leaseId} FOR UPDATE""")
            .ToListAsync(cancellationToken);

        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// The task's row, locked for the read-modify-write a revision or a transition performs. A revision
    /// reads the highest number under this lock so two concurrent appends cannot agree on one, and a
    /// transition judges the edge against the row as it stands rather than a value read before the lock.
    /// SPEC §11.1.
    /// </summary>
    public static async Task<TaskRecord?> LockTaskAsync(
        ControlPlaneDbContext db,
        long taskId,
        CancellationToken cancellationToken)
    {
        var rows = await db.Tasks
            .FromSql($"""SELECT * FROM control_plane.tasks WHERE "TaskId" = {taskId} FOR UPDATE""")
            .ToListAsync(cancellationToken);

        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// One round's row, locked for the read-modify-write the loop performs. The lock makes "the round has no
    /// reviewer yet" and "the round has no verdict yet" decisions stand against a concurrent instance, while the
    /// composite primary key and the run indexes are the last line of defense. SPEC §5 step 9.
    /// </summary>
    public static async Task<TaskIterationRecord?> LockIterationAsync(
        ControlPlaneDbContext db,
        long taskId,
        long requirementsRevision,
        long round,
        CancellationToken cancellationToken)
    {
        var rows = await db.TaskIterations
            .FromSql($"""SELECT * FROM control_plane.task_iterations WHERE "TaskId" = {taskId} AND "RequirementsRevision" = {requirementsRevision} AND "Round" = {round} FOR UPDATE""")
            .ToListAsync(cancellationToken);

        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// The worker's row, locked for a read-modify-write. Registration decides its write from this read
    /// — including whether a platform <c>Unready</c> verdict stands — so a concurrent writer must not
    /// be able to replace the state between the read and the commit. ADR-0025.
    /// </summary>
    public static async Task<WorkerRecord?> LockWorkerAsync(
        ControlPlaneDbContext db,
        string workerId,
        CancellationToken cancellationToken)
    {
        var rows = await db.Workers
            .FromSql($"""SELECT * FROM control_plane.workers WHERE "WorkerId" = {workerId} FOR UPDATE""")
            .ToListAsync(cancellationToken);

        return rows.Count == 0 ? null : rows[0];
    }
}
