namespace Boundwright.Contracts.Lifecycle;

/// <summary>
/// The stable identities the dev↔review loop gives its two agents. They are <c>AgentDefinition</c>-shaped
/// names (DNS-label style) rather than display labels, so an audit row and a run row say which role acted
/// without a second mapping table. SPEC §9, §11.1.
/// </summary>
/// <remarks>
/// The developer identity is the one an operator-created run may use; the reviewer identity is minted by the
/// Control Plane. They are distinct on purpose: a run whose <see cref="AgentRun.AgentId"/> is the reviewer is
/// never a developer attempt, and a reviewer verdict cannot be mistaken for an implementation run. SPEC §9
/// requires the audit to say which role acted.
/// </remarks>
public static class LoopAgentIds
{
    /// <summary>The developer agent that implements a round. SPEC §5 steps 5–6.</summary>
    public const string Developer = "boundwright-developer";

    /// <summary>The reviewer agent that reviews a round's pull request. SPEC §5 steps 7–9.</summary>
    public const string Reviewer = "boundwright-reviewer";
}
