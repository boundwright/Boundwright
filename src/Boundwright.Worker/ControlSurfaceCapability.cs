using System.Security.Cryptography;
using System.Text;
using Boundwright.ControlPlaneClients;

namespace Boundwright.Worker;

/// <summary>
/// The per-run capability a Supervisor presents alongside the lease tuple. The tuple is identity, not proof: run and
/// lease ids are database identities and the epoch increments, so any attempt namespace that can reach the Worker could
/// otherwise speak with the Worker's Control Plane credential. The capability is derived from the Worker's own
/// credential and the exact lease it holds, so it is stable across a Worker restart, differs per lease, and never leaves
/// the Worker and the attempt's purpose-built Secret. SPEC §6.2, §11.3, ADR-0045.
/// </summary>
public static class ControlSurfaceCapability
{
    /// <summary>The request header carrying the capability. It is not <c>Authorization</c>: the Supervisor still holds
    /// no Control Plane credential, and a caller-supplied <c>Authorization</c> is ignored. ADR-0045.</summary>
    public const string HeaderName = "X-Boundwright-Control-Capability";

    /// <summary>
    /// Derives the capability for one held lease. The Worker's bearer token is the key, so a different Worker or a
    /// rotated credential cannot mint the same capability, and the lease tuple is the message, so a new epoch or lease
    /// rotates it. Hex keeps the header safe without a padding or alphabet that a client might normalize.
    /// </summary>
    public static string For(WorkerControlPlaneOptions options, WorkerLease lease)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(lease);

        if (string.IsNullOrWhiteSpace(options.Token))
        {
            throw new InvalidOperationException("The Worker's Control Plane credential is required to derive a control-surface capability.");
        }

        var message = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{options.WorkerId}\n{lease.RunId}\n{lease.LeaseId}\n{lease.LeaseEpoch}");
        var digest = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(options.Token),
            Encoding.UTF8.GetBytes(message));

        return Convert.ToHexStringLower(digest);
    }

    /// <summary>Compares a presented capability in constant time, treating a missing value as a refusal.</summary>
    public static bool Matches(string? presented, string expected)
    {
        if (string.IsNullOrEmpty(presented) || string.IsNullOrEmpty(expected))
        {
            return false;
        }

        var left = Encoding.UTF8.GetBytes(presented);
        var right = Encoding.UTF8.GetBytes(expected);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }
}
