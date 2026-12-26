using Boundwright.Contracts.Tasks;

namespace Boundwright.ControlPlane.Iterations;

/// <summary>
/// The persistence boundary for the dev↔review loop. One call performs one bounded pass over the iteration table,
/// and every round is advanced in its own locked transaction, so a restart resumes the same round and two Control
/// Plane instances cannot act twice. SPEC §5 step 9, ADR-0023.
/// </summary>
public interface ITaskIterationStore
{
    /// <summary>
    /// Advances up to <paramref name="maxIterations"/> rounds that are ready for their next step: record a first
    /// developer run as round 1, start a reviewer at the observed head SHA, or read the reviewer's verdict and
    /// either finish the task or start the next developer round. Returns how many rounds changed. SPEC §5 step 9.
    /// </summary>
    Task<int> ReconcileAsync(DateTimeOffset now, int maxIterations, CancellationToken cancellationToken);

    /// <summary>
    /// One round in the caller's project, or null when it does not exist there. The project predicate is part of
    /// the query, so another project's round is the same miss an unknown round is. SPEC §12.3, ADR-0030.
    /// </summary>
    Task<TaskIteration?> FindAsync(
        long taskId,
        long projectId,
        long requirementsRevision,
        long round,
        CancellationToken cancellationToken);
}
