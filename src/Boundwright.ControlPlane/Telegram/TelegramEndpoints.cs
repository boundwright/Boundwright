using Boundwright.ControlPlane.Authorization;
using Boundwright.ControlPlane.Persistence;
using Microsoft.AspNetCore.Mvc;

namespace Boundwright.ControlPlane.Telegram;

public static class TelegramEndpoints
{
    /// <summary>How many pending notifications one claim returns when the caller names no batch size.</summary>
    private const int DefaultNotificationBatch = 10;

    /// <summary>The largest batch one claim returns, so a single request cannot hold every row.</summary>
    private const int MaxNotificationBatch = 50;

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
        endpoints.MapGet("/v1/telegram/notifications/{botId:long}", ClaimNotificationsAsync)
            .RequireAuthorization(ControlPlaneCapabilities.Telegram);
        endpoints.MapPost("/v1/telegram/notifications/{notificationId:long}/deliveries", ReportDeliveryAsync)
            .RequireAuthorization(ControlPlaneCapabilities.Telegram);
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
        if (ValidateOwnerId(request.OwnerId, out var ownerId) is { } validation)
        {
            return validation;
        }

        if (ownerId is not { } normalizedOwnerId)
        {
            throw new InvalidOperationException("Owner id validation returned no normalized value.");
        }

        var result = await store.AcquireLeaseAsync(request.BotId, normalizedOwnerId, cancellationToken);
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
        if (ValidateOwnerId(request.OwnerId, out var ownerId) is { } validation)
        {
            return validation;
        }

        if (ownerId is not { } normalizedOwnerId)
        {
            throw new InvalidOperationException("Owner id validation returned no normalized value.");
        }

        var result = await store.RenewLeaseAsync(botId, normalizedOwnerId, request.Generation, cancellationToken);
        return LeaseResult(result);
    }

    private static async Task<IResult> ReleaseLeaseAsync(
        long botId,
        [FromBody] TelegramPollerLeaseRequest request,
        ITelegramIntakeStore store,
        CancellationToken cancellationToken)
    {
        if (ValidateOwnerId(request.OwnerId, out var ownerId) is { } validation)
        {
            return validation;
        }

        if (ownerId is not { } normalizedOwnerId)
        {
            throw new InvalidOperationException("Owner id validation returned no normalized value.");
        }

        var result = await store.ReleaseLeaseAsync(botId, normalizedOwnerId, request.Generation, cancellationToken);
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
        ITelegramIntakeStore store,
        CancellationToken cancellationToken)
    {
        return Results.Ok(await store.ListRefusalsAsync(cancellationToken));
    }

    /// <summary>
    /// Hands the transport the pending outbound notifications of its bot, claiming them for its owner id so
    /// two instances never send the same message. The message text is already composed and bounded by the
    /// Control Plane, so the transport relays it and cannot extend it. SPEC §16.10, ADR-0055.
    /// </summary>
    private static async Task<IResult> ClaimNotificationsAsync(
        long botId,
        [FromQuery] string? ownerId,
        [FromQuery] int? max,
        ITelegramNotificationStore store,
        CancellationToken cancellationToken)
    {
        if (ValidateOwnerId(ownerId, out var normalized) is { } validation)
        {
            return validation;
        }

        if (normalized is not { } owner)
        {
            throw new InvalidOperationException("Owner id validation returned no normalized value.");
        }

        var limit = Math.Clamp(max ?? DefaultNotificationBatch, 1, MaxNotificationBatch);
        var claimed = await store.ClaimAsync(botId, owner, limit, cancellationToken);
        return Results.Ok(new
        {
            notifications = claimed.Select(n => new
            {
                notificationId = n.NotificationId,
                chatId = n.ChatId,
                message = n.Message,
            }),
        });
    }

    private static async Task<IResult> ReportDeliveryAsync(
        long notificationId,
        [FromBody] TelegramNotificationDeliveryRequest request,
        ITelegramNotificationStore store,
        CancellationToken cancellationToken)
    {
        if (ValidateOwnerId(request.OwnerId, out var normalized) is { } validation)
        {
            return validation;
        }

        if (normalized is not { } owner)
        {
            throw new InvalidOperationException("Owner id validation returned no normalized value.");
        }

        var outcome = await store.ReportAsync(
            notificationId,
            request with { OwnerId = owner },
            cancellationToken);

        return outcome switch
        {
            TelegramNotificationDeliveryOutcome.Accepted => Results.Ok(new { accepted = true }),
            TelegramNotificationDeliveryOutcome.Unknown => Results.NotFound(new { reason = "UnknownNotification" }),
            TelegramNotificationDeliveryOutcome.NotClaimed => Results.Conflict(new { reason = "NotificationNotClaimed" }),
            _ => throw new InvalidOperationException(
                $"Unhandled Telegram notification outcome {outcome}."),
        };
    }

    private static IResult LeaseResult(TelegramPollerLeaseResult result) => result switch
    {
        TelegramPollerLeaseResult.Granted granted => Results.Ok(
            new { generation = granted.Generation, expiresAt = granted.ExpiresAt }),
        TelegramPollerLeaseResult.Refused => Results.Conflict(new { reason = "StalePollerLease" }),
        TelegramPollerLeaseResult.Unavailable => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
        _ => throw new InvalidOperationException($"Unhandled Telegram lease result {result.GetType().Name}."),
    };

    private static IResult? ValidateOwnerId(string? value, out string? normalized)
    {
        normalized = IdentifierRules.Normalize(value, out var problem);
        return problem switch
        {
            null => null,
            IdentifierProblem.Missing => Results.BadRequest(new { reason = "OwnerIdRequired" }),
            IdentifierProblem.TooLong => Results.BadRequest(new { reason = "OwnerIdTooLong" }),
            IdentifierProblem.ControlCharacter => Results.BadRequest(new { reason = "OwnerIdInvalid" }),
            var unexpected => throw new InvalidOperationException($"Unhandled identifier problem {unexpected}."),
        };
    }
}
