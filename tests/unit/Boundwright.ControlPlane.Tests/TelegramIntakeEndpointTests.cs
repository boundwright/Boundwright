using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Boundwright.Contracts.Audit;
using Boundwright.ControlPlane.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Boundwright.ControlPlane.Tests;

public sealed class TelegramIntakeEndpointTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const long BotId = 123456;
    private const long SenderNumericId = 12345;
    private const long ChatId = -100;
    private const string ActorId = "telegram-http-owner";

    public async Task InitializeAsync() => await fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Create_returns_201_and_replay_returns_200_with_the_same_task_and_marker()
    {
        var projectId = await CreateProjectAsync();
        var settings = new Dictionary<string, string?>
        {
            ["ControlPlane:Telegram:Enabled"] = "true",
            ["ControlPlane:Telegram:BotId"] = BotId.ToString(),
            ["ControlPlane:Telegram:Senders:0:NumericId"] = SenderNumericId.ToString(),
            ["ControlPlane:Telegram:Senders:0:ActorId"] = ActorId,
            ["ControlPlane:Telegram:Projects:0:Alias"] = "telegram",
            ["ControlPlane:Telegram:Projects:0:ProjectId"] = projectId.ToString(),
            ["ControlPlane:Telegram:Bindings:0:ChatId"] = ChatId.ToString(),
            ["ControlPlane:Telegram:Bindings:0:ProjectId"] = projectId.ToString(),
            ["ControlPlane:Telegram:Bindings:0:RepositoryUrl"] = "https://example.test/telegram",
            ["ControlPlane:Telegram:Bindings:0:Branch"] = "main",
        };
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString,
            subject: "telegram-bot",
            extraSettings: settings,
            scoping: ProjectScopingOptions.NoClaim);
        using var client = factory.CreateClient();

        var overlongOwnerId = new string('o', 201);
        var invalidAcquire = await client.PostAsJsonAsync(
            "/v1/telegram/poller/leases",
            new { botId = BotId, ownerId = overlongOwnerId });
        Assert.Equal(HttpStatusCode.BadRequest, invalidAcquire.StatusCode);

        var leaseResponse = await client.PostAsJsonAsync(
            "/v1/telegram/poller/leases",
            new { botId = BotId, ownerId = "poller-a" });
        Assert.Equal(HttpStatusCode.OK, leaseResponse.StatusCode);
        var lease = await leaseResponse.Content.ReadFromJsonAsync<JsonObject>();
        var generation = lease!["generation"]!.GetValue<long>();

        var invalidRenew = await client.PutAsJsonAsync(
            $"/v1/telegram/poller/leases/{BotId}",
            new { botId = BotId, ownerId = overlongOwnerId, generation });
        using var invalidReleaseRequest = new HttpRequestMessage(
            HttpMethod.Delete,
            $"/v1/telegram/poller/leases/{BotId}")
        {
            Content = JsonContent.Create(new { botId = BotId, ownerId = overlongOwnerId, generation }),
        };
        var invalidRelease = await client.SendAsync(invalidReleaseRequest);
        Assert.Equal(HttpStatusCode.BadRequest, invalidRenew.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalidRelease.StatusCode);

        var payload = new
        {
            botId = BotId,
            senderNumericId = SenderNumericId,
            chatId = ChatId,
            updateId = 10,
            pollerGeneration = generation,
            text = "/implement telegram keep this verbatim",
        };
        var createdResponse = await client.PostAsJsonAsync("/v1/telegram/intake", payload);
        var created = await createdResponse.Content.ReadFromJsonAsync<JsonObject>();
        var replayResponse = await client.PostAsJsonAsync("/v1/telegram/intake", payload);
        var replay = await replayResponse.Content.ReadFromJsonAsync<JsonObject>();

        Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replayResponse.StatusCode);
        Assert.False(created!["replay"]!.GetValue<bool>());
        Assert.True(replay!["replay"]!.GetValue<bool>());
        Assert.Equal(created["taskId"]!.GetValue<long>(), replay["taskId"]!.GetValue<long>());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Persistence.ControlPlaneDbContext>();
        Assert.Equal(1, await db.Tasks.CountAsync());
        Assert.Equal(1, await db.TelegramUpdates.CountAsync());
    }

    [Fact]
    public async Task A_token_without_telegram_is_refused_403_and_that_refusal_is_audited()
    {
        // The bot's numeric-id request without the `telegram` capability is an ordinary capability refusal:
        // the handler never runs, no task is written, and the refusal is a durable row under the bot's
        // subject. ADR-0031, ADR-0034, ADR-0051.
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString,
            subject: "telegram-bot",
            capabilities: [.. ControlPlaneCapabilities.All.Where(capability =>
                !string.Equals(capability, ControlPlaneCapabilities.Telegram, StringComparison.Ordinal))],
            scoping: ProjectScopingOptions.NoClaim);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/v1/telegram/intake", new
        {
            botId = BotId,
            senderNumericId = SenderNumericId,
            chatId = ChatId,
            updateId = 20,
            pollerGeneration = 1,
            text = "/implement telegram #42",
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("CapabilityRequired", problem!["reason"]!.GetValue<string>());
        Assert.Equal(ControlPlaneCapabilities.Telegram, problem["capability"]!.GetValue<string>());

        await using var db = await fixture.CreateDbContextAsync();
        var refusal = await db.AuditEvents.SingleAsync(row =>
            row.ActorId == "telegram-bot"
            && row.Capability == ControlPlaneCapabilities.Telegram);
        Assert.Equal(AuditDecision.Refused, refusal.Decision);
        Assert.Equal(AuditDecisionReason.CapabilityRequired, refusal.Reason);
        Assert.Equal(0, await db.Tasks.CountAsync());
        Assert.Equal(0, await db.TelegramUpdates.CountAsync());
    }

    private async Task<long> CreateProjectAsync()
    {
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString,
            subject: ActorId,
            scoping: ProjectScopingOptions.NoClaim);
        using var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/v1/projects", new { displayName = "Telegram HTTP project" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["projectId"]!.GetValue<long>();
    }
}
