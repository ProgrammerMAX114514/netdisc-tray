// SPDX-License-Identifier: Apache-2.0

namespace NetDisc.Core.Switching;

/// <summary>
/// Identity of an adapter that takes part in switching.
/// </summary>
/// <param name="InterfaceId">Interface GUID at the time the target was chosen.</param>
/// <param name="ConnectionName">Connection name at the time the target was chosen.</param>
/// <param name="PnpDeviceId">PnP device instance id, the most stable of the three.</param>
/// <remarks>
/// The connection name is kept for diagnostics and as a last resort. Switching
/// resolves the adapter again before acting, because a user can rename a
/// connection between the moment a target is chosen and the moment it is used,
/// and a renamed adapter would otherwise be acted on under a stale name.
/// </remarks>
public sealed record SwitchTarget(string InterfaceId, string ConnectionName, string? PnpDeviceId)
{
    /// <summary>Creates a target from a classified adapter.</summary>
    public static SwitchTarget From(Adapters.AdapterSnapshot snapshot)
    {
        System.ArgumentNullException.ThrowIfNull(snapshot);
        var facts = snapshot.Facts;
        return new SwitchTarget(facts.InterfaceId, facts.ConnectionName, facts.PnpDeviceId);
    }
}
