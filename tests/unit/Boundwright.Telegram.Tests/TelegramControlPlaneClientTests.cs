using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Boundwright.Telegram.Tests;

/// <summary>
/// The Control Plane intake contract as the adapter reads it: a creation sends a reply, a replay marker
/// consumes the update silently, and an unsupported message is terminal without a reply. That is what makes
/// a Telegram retry produce at most one task and at most one reply
/// ([ADR-0054](../../../docs/adr/0054-telegram-intake-realization.md)).
/// </summary>
public sealed class TelegramControlPlaneClientTests
{
    private static TelegramAdapterOptions Options() => new()
    {
        BotId = 123456,
        BotToken = "123456:bot-token",
        ControlPlaneBaseUrl = "http://control-plane.test",
        ControlPlaneToken = "control-plane-token",
        PollerOwnerId = "poller-a",
    };

    private static (TelegramControlPlaneClient Client, RecordingHttpHandler Handler) Create(
        HttpStatusCode status,
        string body)
    {
        var handler = new RecordingHttpHandler
        {
            Response = _ => new HttpResponseMessage(status)
            {
                Content = new StringContent(body),
            },
        };
        return (
            new TelegramControlPlaneClient(
                new HttpClient(handler),
                Options(),
                NullLogger<TelegramControlPlaneClient>.Instance),
            handler);
    }

    private static TelegramIntakeSubmission Submission() =>
        new(123456, 12345, -100, 41, 7, 9, "/implement boundwright #42");

    [Fact]
    public async Task A_creation_reports_the_task_state_and_next_offset()
    {
        var (client, handler) = Create(
            HttpStatusCode.Created,
            """{"taskId":42,"state":"Proposed","requirementsRevision":1,"replay":false,"nextOffset":42}""");

        var outcome = await client.SubmitAsync(Submission(), CancellationToken.None);

        var created = Assert.IsType<TelegramIntakeOutcome.Created>(outcome);
        Assert.Equal(42, created.TaskId);
        Assert.Equal("Proposed", created.State);
        Assert.Equal(42, created.NextOffset);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal("control-plane-token", request.Headers.Authorization?.Parameter);
        Assert.Contains("/v1/telegram/intake", request.RequestUri?.AbsolutePath, StringComparison.Ordinal);
        Assert.DoesNotContain("bot-token", Assert.Single(handler.RequestBodies), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_replay_is_recognized_and_never_looks_like_a_creation()
    {
        var (client, _) = Create(
            HttpStatusCode.OK,
            """{"taskId":42,"state":"Proposed","requirementsRevision":1,"replay":true,"nextOffset":42}""");

        var outcome = await client.SubmitAsync(Submission(), CancellationToken.None);

        var replay = Assert.IsType<TelegramIntakeOutcome.Replay>(outcome);
        Assert.Equal(42, replay.TaskId);
        Assert.Equal(42, replay.NextOffset);
        Assert.IsNotType<TelegramIntakeOutcome.Created>(outcome);
    }

    [Fact]
    public async Task A_terminal_answer_advances_the_offset_without_a_task()
    {
        var (client, _) = Create(
            HttpStatusCode.OK,
            """{"terminal":true,"reason":"SenderNotAllowlisted","nextOffset":42}""");

        var outcome = await client.SubmitAsync(Submission(), CancellationToken.None);

        var terminal = Assert.IsType<TelegramIntakeOutcome.Terminal>(outcome);
        Assert.Equal(42, terminal.NextOffset);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, typeof(TelegramIntakeOutcome.StaleGeneration))]
    [InlineData(HttpStatusCode.BadRequest, typeof(TelegramIntakeOutcome.InvalidBot))]
    [InlineData(HttpStatusCode.ServiceUnavailable, typeof(TelegramIntakeOutcome.Unavailable))]
    public async Task A_refusal_is_a_closed_outcome(HttpStatusCode status, Type expected)
    {
        var (client, _) = Create(status, """{"reason":"refused"}""");

        var outcome = await client.SubmitAsync(Submission(), CancellationToken.None);

        Assert.IsType(expected, outcome);
    }

    [Fact]
    public async Task An_offset_read_resumes_from_the_durable_value()
    {
        var (client, handler) = Create(HttpStatusCode.OK, """{"nextOffset":42}""");

        var outcome = await client.ReadOffsetAsync(CancellationToken.None);

        var durable = Assert.IsType<TelegramOffsetOutcome.Read>(outcome);
        Assert.Equal(42, durable.NextOffset);
        Assert.Contains(
            "/v1/telegram/poller/offsets/123456",
            Assert.Single(handler.RequestUris),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stored_offset_that_is_absent_is_a_read_with_no_offset()
    {
        var (client, _) = Create(HttpStatusCode.OK, """{"nextOffset":null}""");

        var outcome = await client.ReadOffsetAsync(CancellationToken.None);

        var durable = Assert.IsType<TelegramOffsetOutcome.Read>(outcome);
        Assert.Null(durable.NextOffset);
    }

    [Fact]
    public async Task A_failed_offset_read_is_not_a_missing_offset()
    {
        var (client, _) = Create(HttpStatusCode.ServiceUnavailable, """{"reason":"unavailable"}""");

        var outcome = await client.ReadOffsetAsync(CancellationToken.None);

        Assert.IsType<TelegramOffsetOutcome.Failed>(outcome);
    }

    [Fact]
    public async Task An_offset_that_is_not_a_number_is_refused_rather_than_read_as_none()
    {
        var (client, _) = Create(HttpStatusCode.OK, """{"nextOffset":"42"}""");

        var outcome = await client.ReadOffsetAsync(CancellationToken.None);

        Assert.IsType<TelegramOffsetOutcome.Failed>(outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, "[]")]
    [InlineData(HttpStatusCode.Created, "null")]
    [InlineData(HttpStatusCode.Created, "42")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, "null")]
    [InlineData(HttpStatusCode.OK, "42")]
    public async Task An_intake_answer_that_is_not_a_json_object_is_unavailable(
        HttpStatusCode status,
        string body)
    {
        var (client, _) = Create(status, body);

        var outcome = await client.SubmitAsync(Submission(), CancellationToken.None);

        Assert.IsType<TelegramIntakeOutcome.Unavailable>(outcome);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("42")]
    public async Task An_offset_read_of_a_body_that_is_not_a_json_object_is_a_failure(string body)
    {
        var (client, _) = Create(HttpStatusCode.OK, body);

        var outcome = await client.ReadOffsetAsync(CancellationToken.None);

        Assert.IsType<TelegramOffsetOutcome.Failed>(outcome);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("42")]
    public async Task A_lease_grant_that_is_not_a_json_object_is_unavailable(string body)
    {
        var (client, _) = Create(HttpStatusCode.OK, body);

        var outcome = await client.AcquireLeaseAsync(CancellationToken.None);

        Assert.IsType<TelegramLeaseOutcome.Unavailable>(outcome);
    }

    [Fact]
    public async Task A_lease_grant_carries_its_generation_and_expiry()
    {
        var (client, handler) = Create(
            HttpStatusCode.OK,
            """{"generation":3,"expiresAt":"2026-12-28T10:00:00+00:00"}""");

        var outcome = await client.AcquireLeaseAsync(CancellationToken.None);

        var granted = Assert.IsType<TelegramLeaseOutcome.Granted>(outcome);
        Assert.Equal(3, granted.Generation);
        Assert.Equal(new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero), granted.ExpiresAt);
        using var body = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal(123456, body.RootElement.GetProperty("botId").GetInt64());
        Assert.Equal("poller-a", body.RootElement.GetProperty("ownerId").GetString());
    }

    [Fact]
    public async Task A_notification_read_returns_the_claimed_rows()
    {
        var (client, handler) = Create(
            HttpStatusCode.OK,
            """{"notifications":[{"notificationId":11,"chatId":-100,"message":"Task 42 reached consensus."}]}""");

        var outcome = await client.ReadNotificationsAsync(123456, "poller-a", 10, CancellationToken.None);

        var read = Assert.IsType<TelegramNotificationOutcome.Read>(outcome);
        var notification = Assert.Single(read.Notifications);
        Assert.Equal(11, notification.NotificationId);
        Assert.Equal(-100, notification.ChatId);
        Assert.Equal("Task 42 reached consensus.", notification.Message);
        Assert.Contains("ownerId=poller-a", handler.RequestUris[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_notification_entry_without_its_message_is_a_failed_read_rather_than_an_empty_batch()
    {
        var (client, _) = Create(
            HttpStatusCode.OK,
            """{"notifications":[{"notificationId":11,"chatId":-100}]}""");

        var outcome = await client.ReadNotificationsAsync(123456, "poller-a", 10, CancellationToken.None);

        Assert.IsType<TelegramNotificationOutcome.Failed>(outcome);
    }

    [Fact]
    public async Task A_notification_read_that_is_not_an_object_is_a_failed_read()
    {
        var (client, _) = Create(HttpStatusCode.OK, "[]");

        var outcome = await client.ReadNotificationsAsync(123456, "poller-a", 10, CancellationToken.None);

        Assert.IsType<TelegramNotificationOutcome.Failed>(outcome);
    }

    [Fact]
    public async Task A_notification_report_is_accepted_only_on_200()
    {
        var (accepted, _) = Create(HttpStatusCode.OK, "{}");
        var (refused, _) = Create(HttpStatusCode.Conflict, "{}");

        Assert.Equal(
            TelegramNotificationReportOutcome.Accepted,
            await accepted.ReportNotificationAsync(
                11,
                new TelegramNotificationDelivery(123456, "poller-a", true, null),
                CancellationToken.None));
        Assert.Equal(
            TelegramNotificationReportOutcome.Refused,
            await refused.ReportNotificationAsync(
                11,
                new TelegramNotificationDelivery(123456, "poller-a", false, "BotApiRefused"),
                CancellationToken.None));
    }
}
