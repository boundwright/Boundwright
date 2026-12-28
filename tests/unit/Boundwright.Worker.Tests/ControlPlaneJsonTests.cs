using System.Text.Json;
using Boundwright.Contracts.Lifecycle;

namespace Boundwright.Worker.Tests;

/// <summary>
/// The shared clients must read the enums the Control Plane writes. Before this, the Worker's command pull threw
/// <c>JsonException: The JSON value could not be converted to AgentCommandType</c> on the first command, and because the
/// pull runs on a background service that exception took the Worker process down (exit 133) whenever an operator
/// submitted a <c>Kill</c>. Measured on the local install, #117.
/// </summary>
public sealed class ControlPlaneJsonTests
{
    /// <summary>
    /// The exact shape the Control Plane's command-pull endpoint emits, copied from an observed response rather than
    /// written from the type: the point is that the two sides agree on the wire, not that a round trip through our own
    /// serializer is self-consistent.
    /// </summary>
    private const string PullBody = """
        {
          "nextSequence": 7,
          "hasMore": false,
          "commands": [
            {
              "commandId": 4,
              "runId": 7,
              "sequence": 7,
              "type": "Kill",
              "attempt": 1,
              "finalizationToken": null,
              "credentialExpiresAt": null,
              "mode": "Immediate",
              "message": null,
              "gracePeriodSeconds": 30,
              "actions": ["SaveCheckpoint"]
            }
          ]
        }
        """;

    [Fact]
    public void ACommandPullBodyWithStringEnumsDeserializes()
    {
        var body = JsonSerializer.Deserialize<CommandPullBody>(PullBody, ControlPlaneJson.Options);

        Assert.NotNull(body);
        Assert.Equal(7, body.NextSequence);
        var command = Assert.Single(body.Commands);
        Assert.Equal(AgentCommandType.Kill, command.Type);
        Assert.Equal(DeliveryMode.Immediate, command.Mode);
        Assert.Equal(FinalizationAction.SaveCheckpoint, Assert.Single(command.Actions!));
    }

    [Fact]
    public void TheConvertedCommandKeepsItsDurationAndMode()
    {
        var body = JsonSerializer.Deserialize<CommandPullBody>(PullBody, ControlPlaneJson.Options);
        var worker = Assert.Single(body!.Commands).ToWorkerCommand();

        Assert.Equal(AgentCommandType.Kill, worker.Type);
        Assert.Equal(DeliveryMode.Immediate, worker.Mode);
        Assert.Equal(TimeSpan.FromSeconds(30), worker.GracePeriod);
    }

    [Fact]
    public void ANumberIsNotAcceptedForAnEnum_TheApiNeverSendsOne()
    {
        // allowIntegerValues stays false, so a numeric type is a malformed body rather than a silently different command:
        // the numeric value of an enum is an implementation detail this contract does not publish.
        const string numeric = """{"nextSequence":0,"hasMore":false,"commands":[{"commandId":1,"runId":1,"sequence":1,"type":7,"attempt":1,"mode":0}]}""";
        Assert.ThrowsAny<JsonException>(() =>
            JsonSerializer.Deserialize<CommandPullBody>(numeric, ControlPlaneJson.Options));
    }
}
