// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace NetDisc.Core.State;

/// <summary>Intent recorded in the journal when adapters were switched off.</summary>
public enum JournalMode
{
    /// <summary>The tool believes it disabled the adapters listed in the journal.</summary>
    Disconnected = 0,
}

/// <summary>One adapter recorded before it was touched.</summary>
/// <param name="PnpDeviceId">PnP device instance id, used as the stable identity.</param>
/// <param name="InterfaceId">Interface GUID at the time of the switch.</param>
/// <param name="ConnectionName">Connection name at the time of the switch, for diagnostics only.</param>
/// <param name="WasEnabled">True when the adapter was enabled before the tool touched it.</param>
/// <remarks>
/// No MAC address, SSID, IP address, host name or user name is recorded. Only
/// the fields required to find the adapter again and to decide whether enabling
/// it would restore the previous state.
/// </remarks>
public sealed record JournalEntry(
    [property: JsonPropertyName("pnp_device_id")] string? PnpDeviceId,
    [property: JsonPropertyName("interface_id")] string InterfaceId,
    [property: JsonPropertyName("connection_name")] string ConnectionName,
    [property: JsonPropertyName("was_enabled")] bool WasEnabled);

/// <summary>
/// Write-ahead record of adapters the tool is about to disable.
/// </summary>
/// <param name="Version">Schema version; a document with another version is treated as unreadable.</param>
/// <param name="Mode">What the tool was trying to do.</param>
/// <param name="UpdatedUtc">When the document was written, in ISO 8601 UTC.</param>
/// <param name="Entries">Adapters that took part in the operation.</param>
public sealed record StateDocument(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("mode")] JournalMode Mode,
    [property: JsonPropertyName("updated_utc")] string UpdatedUtc,
    [property: JsonPropertyName("entries")] IReadOnlyList<JournalEntry> Entries)
{
    /// <summary>Schema version written by this build.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Creates a document for a disconnect that is about to start.</summary>
    public static StateDocument CreateDisconnected(string updatedUtc, IReadOnlyList<JournalEntry> entries) =>
        new(CurrentVersion, JournalMode.Disconnected, updatedUtc, entries);
}
