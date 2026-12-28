using Boundwright.Telegram;

namespace Boundwright.Telegram.Tests;

/// <summary>A scripted Control Plane: lease, offset, and intake answers without a database.</summary>
public sealed class FakeTelegramControlPlaneClient : ITelegramControlPlaneClient
{
    private static readonly DateTimeOffset Expiry = DateTimeOffset.UnixEpoch.AddHours(1);

    public TelegramLeaseOutcome Acquire { get; set; } = new TelegramLeaseOutcome.Granted(1, Expiry);

    public TelegramLeaseOutcome Renew { get; set; } = new TelegramLeaseOutcome.Granted(1, Expiry);

    public Queue<TelegramLeaseOutcome> Renewals { get; } = new();

    public int AcquireCalls { get; private set; }

    public int ReleaseCalls { get; private set; }

    public long? Offset { get; set; }

    public List<TelegramIntakeSubmission> Submissions { get; } = [];

    public Queue<TelegramIntakeOutcome> Outcomes { get; } = new();

    public Task<TelegramLeaseOutcome> AcquireLeaseAsync(CancellationToken cancellationToken)
    {
        AcquireCalls++;
        return Task.FromResult(Acquire);
    }

    public Task<TelegramLeaseOutcome> RenewLeaseAsync(long generation, CancellationToken cancellationToken) =>
        Task.FromResult(Renewals.Count > 0 ? Renewals.Dequeue() : Renew);

    public Task<TelegramLeaseOutcome> ReleaseLeaseAsync(long generation, CancellationToken cancellationToken)
    {
        ReleaseCalls++;
        return Task.FromResult<TelegramLeaseOutcome>(new TelegramLeaseOutcome.Granted(generation, Expiry));
    }

    public Task<long?> ReadOffsetAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Offset);

    public Task<TelegramIntakeOutcome> SubmitAsync(
        TelegramIntakeSubmission submission,
        CancellationToken cancellationToken)
    {
        Submissions.Add(submission);
        return Task.FromResult(
            Outcomes.Count > 0
                ? Outcomes.Dequeue()
                : new TelegramIntakeOutcome.Terminal((submission.UpdateId + 1)));
    }
}
