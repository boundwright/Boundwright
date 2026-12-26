namespace Boundwright.Contracts.Lifecycle;

/// <summary>
/// Which side of the dev↔review loop a run executes. A round has at most one developer run and one reviewer run,
/// and the role is part of the run's durable identity so two rounds of the same requirements revision cannot
/// collide. SPEC §5 step 9, §11.1.
/// </summary>
/// <remarks>
/// The role is deliberately separate from <see cref="AgentRun.AgentId"/>. The agent id names the
/// <c>AgentDefinition</c> that acted; the role says which side of the loop the run belongs to, so an audit can
/// distinguish "the developer was asked to rework" from "the reviewer was asked to review" without parsing an
/// id. The role is a closed vocabulary in code (SPEC §10), not a lookup table.
/// </remarks>
public enum IterationRole
{
    /// <summary>The run implements or reworks the task's requirements. SPEC §5 steps 5–6.</summary>
    Developer,

    /// <summary>The run reviews a developer run's pull request at one head SHA. SPEC §5 steps 7–9.</summary>
    Reviewer,
}
