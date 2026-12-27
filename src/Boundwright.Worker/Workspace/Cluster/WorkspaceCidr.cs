using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Boundwright.Worker.Workspace.Cluster;

/// <summary>
/// The closed shape of an operator-supplied egress CIDR. A Gateway outside the cluster is admitted only by an explicit
/// address, never by a wildcard or a hostname the API server cannot evaluate (ADR-0040, SPEC §17 SEC-03).
/// </summary>
public static class WorkspaceCidr
{
    public static bool IsValid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1 || value.IndexOf('/', slash + 1) >= 0)
        {
            return false;
        }

        if (!IPAddress.TryParse(value[..slash], out var address))
        {
            return false;
        }

        if (!int.TryParse(value[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix))
        {
            return false;
        }

        var maximum = address.AddressFamily switch
        {
            AddressFamily.InterNetwork => 32,
            AddressFamily.InterNetworkV6 => 128,
            _ => 0,
        };

        return maximum > 0 && prefix > 0 && prefix <= maximum;
    }
}
