using Boundwright.ControlPlane.Authorization;
using Boundwright.ControlPlane.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Boundwright.ControlPlane.Telegram;

public static class TelegramEndpoints
{
    public static IEndpointRouteBuilder MapTelegramEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v1/telegram/intake", IntakeAsync)
            .RequireAuthorization(ControlPlaneCapabilities.Telegram);
        endpoints.MapPost("/v1/telegram/poller/leases", AcquireLeaseAsync)
            .RequireAuthorization(ControlPlaneCapabilities.Telegram);
        endpoints.MapPut("/v1/telegram/poller/leases/{botId:long}", RenewLeaseAsync)
            .RequireAuthorization(ControlPlaneCapabilities.Telegram);
        endpoints.MapDelete("/v1/telegram/poller/leases/{botId:long}", ReleaseLeaseAsync)
            .RequireAuthorization(ControlPlaneCapabilities.Telegram);
        endpoints.MapGet("/v1/telegram/poller/offsets/{botId:long}", ReadOffsetAsync)
            .RequireAuthorization(ControlPlaneCapabilities.Telegram);
        endpoints.MapGet("/v1/telegram/refusals", ListRefusalsAsync)
            .RequireAuthorization(ControlPlaneCapabilities.TelegramRefusals);
        return endpoints;
    }

    private static async Task<IResult> IntakeAsync(
        [FromBody] TelegramIntakeRequest request,
        ITelegramIntakeStore store,
        CancellationToken cancellationToken)
    {
        var result = await store.ProcessAsync(request, cancellationToken);
        return result switch
        {
            TelegramIntakeResult.Created created => Results.Created(
                $"/v1/tasks/{created.TaskId}",
                new { taskId = created.TaskId, state = "Proposed", requirementsRevision = 1, replay = false, nextOffset = created.NextOffset }),
            TelegramIntakeResult.Replay replay => Results.Ok(
                new { taskId = replay.TaskId, state = "Proposed", requirementsRevision = 1, replay = true, nextOffset = replay.NextOffset }),
            TelegramIntakeResult.Terminal terminal => Results.Ok(
                new { terminal = true, terminal.Reason, nextOffset = terminal.NextOffset }),
            TelegramIntakeResult.StaleGeneration => Results.Conflict(new { reason = "StaleGeneration" }),
            TelegramIntakeResult.InvalidBot => Results.BadRequest(new { reason = "UnknownBot" }),
            TelegramIntakeResult.Unavailable => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
            _ => throw new InvalidOperationException($"Unhandled Telegram result {result.GetType().Name}."),
        };
    }

    private static async Task<IResult> AcquireLeaseAsync(
        [FromBody] TelegramPollerLeaseRequest request,
        ITelegramIntakeStore store,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.OwnerId))
        {
            return Results.BadRequest(new { reason = "OwnerIdRequired" });
        }

        var result = await store.AcquireLeaseAsync(request.BotId, request.OwnerId, cancellationToken);
        return result switch
        {
            TelegramPollerLeaseResult.Granted granted => Results.Ok(
                new { generation = granted.Generation, expiresAt = granted.ExpiresAt }),
            TelegramPollerLeaseResult.Refused => Results.Conflict(new { reason = "PollerLeaseHeld" }),
            TelegramPollerLeaseResult.Unavailable => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
            _ => throw new InvalidOperationException($"Unhandled Telegram lease result {result.GetType().Name}."),
        };
    }

    private static async Task<IResult> RenewLeaseAsync(
        long botId,
        [FromBody] TelegramPollerLeaseRequest request,
        ITelegramIntakeStore store,
        CancellationToken cancellationToken)
    {
        var result = await store.RenewLeaseAsync(botId, request.OwnerId, request.Generation, cancellationToken);
        return LeaseResult(result);
    }

    private static async Task<IResult> ReleaseLeaseAsync(
        long botId,
        [FromBody] TelegramPollerLeaseRequest request,
        ITelegramIntakeStore store,
        CancellationToken cancellationToken)
    {
        var result = await store.ReleaseLeaseAsync(botId, request.OwnerId, request.Generation, cancellationToken);
        return LeaseResult(result);
    }

    private static async Task<IResult> ReadOffsetAsync(
        long botId,
        ITelegramIntakeStore store,
        CancellationToken cancellationToken)
    {
        var offset = await store.GetOffsetAsync(botId, cancellationToken);
        return Results.Ok(new { nextOffset = offset });
    }

    private static async Task<IResult> ListRefusalsAsync(
        ControlPlaneDbContext db,
        CancellationToken cancellationToken)
    {
        var refusals = await db.TelegramRefusals
            .AsNoTracking()
            .OrderByDescending(refusal => refusal.RefusalId)
            .Take(100)
            .Select(refusal => new TelegramRefusalResponse(
                refusal.RefusalId,
                refusal.BotId,
                refusal.ChatId,
                refusal.SenderNumericId,
                refusal.MessageId,
                refusal.Decision,
                refusal.Reason,
                refusal.OccurredAt))
            .ToListAsync(cancellationToken);
        return Results.Ok(refusals);
    }

    private static IResult LeaseResult(TelegramPollerLeaseResult result) => result switch
    {
        TelegramPollerLeaseResult.Granted granted => Results.Ok(
            new { generation = granted.Generation, expiresAt = granted.ExpiresAt }),
        TelegramPollerLeaseResult.Refused => Results.Conflict(new { reason = "StalePollerLease" }),
        TelegramPollerLeaseResult.Unavailable => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
        _ => throw new InvalidOperationException($"Unhandled Telegram lease result {result.GetType().Name}."),
    };
}

public sealed class TelegramPollerLeaseRequest
{
    public long BotId { get; set; }
    public string OwnerId { get; set; } = string.Empty;
    public long Generation { get; set; }
}

public sealed record TelegramRefusalResponse(
    long RefusalId,
    long BotId,
    long ChatId,
    long SenderNumericId,
    long? MessageId,
    string Decision,
    string Reason,
    DateTimeOffset OccurredAt);
