namespace Boundwright.ControlPlane.Telegram;

public interface ITelegramIntakeStore
{
    Task<TelegramIntakeResult> ProcessAsync(
        TelegramIntakeRequest request,
        CancellationToken cancellationToken);

    Task<TelegramPollerLeaseResult> AcquireLeaseAsync(
        long botId,
        string ownerId,
        CancellationToken cancellationToken);

    Task<TelegramPollerLeaseResult> RenewLeaseAsync(
        long botId,
        string ownerId,
        long generation,
        CancellationToken cancellationToken);

    Task<TelegramPollerLeaseResult> ReleaseLeaseAsync(
        long botId,
        string ownerId,
        long generation,
        CancellationToken cancellationToken);

    Task<long?> GetOffsetAsync(long botId, CancellationToken cancellationToken);

    Task<IReadOnlyList<TelegramRefusalResponse>> ListRefusalsAsync(CancellationToken cancellationToken);
}
