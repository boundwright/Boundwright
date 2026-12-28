namespace Boundwright.Contracts.Lifecycle;

/// <summary>
/// One worker's right to act on one run, for a bounded time, at one fencing epoch. SPEC §10, §11.3.
/// </summary>
/// <remarks>
/// A lease is data, not a lock: nothing is held open between requests. It expires on its own, so a
/// worker that stops heartbeating loses the run without an operator doing anything, and the next
/// claim picks up the run at a higher <see cref="LeaseEpoch"/>. The epoch, not the lease id, is the
/// authority a write is judged by, which is why <see cref="CheckWrite"/> needs the run's current
/// epoch as well as the presented one. ADR-0021.
/// </remarks>
public sealed record Lease
{
    public required long LeaseId { get; init; }
    public required long RunId { get; init; }
    public required string AttemptId { get; init; }
    public required string WorkerId { get; init; }

    /// <summary>
    /// The run's fencing epoch this grant was minted at. A later claim increments the run's epoch,
    /// so this value is what the holder must present on every call. SPEC §11.3.
    /// </summary>
    public required long LeaseEpoch { get; init; }

    /// <summary>The instant the lease lapses unless it is renewed first.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>When the holder last proved it was alive: grant time for a fresh lease.</summary>
    public required DateTimeOffset HeartbeatAt { get; init; }

    /// <summary>
    /// When the lease stopped being held, either by expiring or by being released. Null while it is
    /// held, which is also what makes "at most one held lease per run" a database constraint.
    /// </summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>
    /// True while this grant is in force. At the expiry instant it has already lapsed, so a
    /// heartbeat must renew strictly before <see cref="ExpiresAt"/> to keep the run. SPEC §11.3.
    /// </summary>
    public bool IsLiveAt(DateTimeOffset now) => EndedAt is null && now < ExpiresAt;

    /// <summary>
    /// Whether a write presented under (<paramref name="workerId"/>, <paramref name="presentedEpoch"/>)
    /// may act on this lease at <paramref name="now"/>. Both the Control Plane and the Worker decide
    /// this with the same function so they cannot disagree about who owns a run. SPEC §11.3.
    /// </summary>
    /// <param name="currentRunEpoch">
    /// The run's current <see cref="AgentRun.LeaseEpoch"/>. It is the authority rather than this
    /// row's epoch: once the run moves past the epoch a lease was minted at, that lease is
    /// superseded even if its own row still looks intact.
    /// </param>
    public LeaseFence CheckWrite(
        long currentRunEpoch,
        string workerId,
        long presentedEpoch,
        DateTimeOffset now) =>
        CheckWrite(currentRunEpoch, workerId, presentedEpoch, AgentRunState.Running, now);

    /// <summary>
    /// The same judgement, told the state of the run it fences.
    /// </summary>
    /// <param name="runState">
    /// The run's current <see cref="AgentRunState"/>. A terminal run is one no write may act on, whatever the lease row
    /// says, so it is judged before liveness. Taking the state rather than a "finished" flag keeps the call site saying
    /// what it knows — <c>CheckWrite(epoch, worker, epoch, run.State, now)</c> — instead of a bare boolean whose meaning
    /// a reader has to look up.
    ///
    /// Not consulting the state was a live defect: finishing a run — by report, by deadline, or by <c>Kill</c> — left its
    /// lease row open, and every later heartbeat and command pull kept succeeding on a run that was over. The Worker
    /// therefore never released the hold and never claimed the next run until the lease's one-hour expiry swept it (#117).
    /// The lease row is still ended where the run ends; this makes correctness independent of that write landing.
    /// </param>
    public LeaseFence CheckWrite(
        long currentRunEpoch,
        string workerId,
        long presentedEpoch,
        AgentRunState runState,
        DateTimeOffset now)
    {
        var authority = CheckAuthority(currentRunEpoch, workerId, presentedEpoch);
        return authority == LeaseFence.Accepted ? MayStillWrite(runState, now) : authority;
    }

    /// <summary>The run's state and this lease's liveness, for a caller whose identity check already passed.</summary>
    private LeaseFence MayStillWrite(AgentRunState runState, DateTimeOffset now)
    {
        if (runState.IsTerminal())
        {
            return LeaseFence.RunFinished;
        }

        return IsLiveAt(now) ? LeaseFence.Accepted : LeaseFence.Lapsed;
    }

    /// <summary>
    /// Whether this lease is the one the caller presents, judged without reference to time or the run's state.
    /// </summary>
    /// <remarks>
    /// Split out for the one caller that must ask "is this the same holder?" before asking "may it still write?" — a
    /// repeat finish report. That report is answered from the row the first report wrote (<c>IsRepeat</c>), which needs the
    /// identity check to succeed on a lease the first report has since ended; folding liveness in would turn an
    /// idempotent retry into a conflict, and folding in the state would hide whether the recorded outcome is this
    /// report's. Every other caller uses <see cref="CheckWrite"/>, which composes this with the state and liveness.
    /// </remarks>
    public LeaseFence CheckAuthority(long currentRunEpoch, string workerId, long presentedEpoch)
    {
        // Ownership first: a different worker learns nothing about the run's epoch from this answer.
        if (WorkerId != workerId)
        {
            return LeaseFence.WrongWorker;
        }

        if (presentedEpoch != currentRunEpoch || LeaseEpoch != currentRunEpoch)
        {
            return LeaseFence.StaleEpoch;
        }

        return LeaseFence.Accepted;
    }

    /// <summary>
    /// A copy of this lease renewed to expire <paramref name="duration"/> after
    /// <paramref name="now"/>. The epoch is unchanged: renewing keeps the same grant of authority.
    /// </summary>
    public Lease Renew(DateTimeOffset now, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(duration),
                duration,
                "A lease must be renewed for a positive duration, or it would be granted already lapsed.");
        }

        return this with { HeartbeatAt = now, ExpiresAt = now + duration };
    }
}
