using Boundwright.Contracts.Lifecycle;
using Boundwright.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Boundwright.ControlPlane.Projects;

/// <summary>
/// Projects in PostgreSQL. Nothing is cached in process: a membership check is a query, so a second
/// instance behind a load balancer reaches the same answer (ADR-0011). SPEC §9.1, §10.
/// </summary>
public sealed class PostgresProjectStore(ControlPlaneDbContext db) : IProjectStore
{
    public async Task<Project> CreateAsync(NewProject project, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);

        var record = new ProjectRecord
        {
            OwnerActorId = project.OwnerActorId,
            DisplayName = project.DisplayName,
            CreatedAt = project.CreatedAt,
        };

        db.Projects.Add(record);
        await db.SaveChangesAsync(cancellationToken);

        // A persistence class never leaves this boundary; the caller gets the domain project. ADR-0030.
        return ToDomain(record);
    }

    public async Task<Project?> FindOwnedAsync(
        long projectId,
        string ownerActorId,
        CancellationToken cancellationToken)
    {
        var record = await db.Projects
            .AsNoTracking()
            .FirstOrDefaultAsync(
                p => p.ProjectId == projectId && p.OwnerActorId == ownerActorId,
                cancellationToken);

        return record is null ? null : ToDomain(record);
    }

    public Task<bool> OwnsAnyAsync(string ownerActorId, CancellationToken cancellationToken) =>
        // The existing OwnerActorId index (ControlPlaneDbContext) serves this lookup; no migration is
        // needed for the second Telegram check.
        db.Projects
            .AsNoTracking()
            .AnyAsync(p => p.OwnerActorId == ownerActorId, cancellationToken);

    private static Project ToDomain(ProjectRecord record) =>
        new(record.ProjectId, record.OwnerActorId, record.DisplayName, record.CreatedAt);
}
