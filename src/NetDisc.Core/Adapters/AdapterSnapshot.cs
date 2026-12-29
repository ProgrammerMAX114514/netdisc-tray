// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Threading;

namespace NetDisc.Core.Adapters;

/// <summary>Enablement state of an adapter, as far as the observation can tell.</summary>
public enum AdapterEnabledState
{
    /// <summary>The device view did not provide a usable enablement value.</summary>
    Unknown = 0,

    /// <summary>The operating system reports the adapter enabled.</summary>
    Enabled,

    /// <summary>The operating system reports the adapter disabled.</summary>
    Disabled,
}

/// <summary>How much of the adapter view an enumeration read successfully.</summary>
public enum AdapterEnumerationCompleteness
{
    /// <summary>Both the network stack and the WMI device view were read.</summary>
    Complete = 0,

    /// <summary>Only the network stack was read; the WMI device view is unavailable.</summary>
    InterfacesOnly,

    /// <summary>Only the WMI device view was read; the network stack is unavailable.</summary>
    DevicesOnly,

    /// <summary>Neither view could be read.</summary>
    Failed,
}

/// <summary>A classified adapter together with its current operational state.</summary>
/// <param name="Facts">Raw facts about the adapter.</param>
/// <param name="EnabledState">Enablement state; unknown when the device view cannot tell.</param>
/// <param name="Classification">Classifier decision and evidence level.</param>
public sealed record AdapterSnapshot(
    AdapterFacts Facts,
    AdapterEnabledState EnabledState,
    AdapterClassification Classification);

/// <summary>One enumeration of the adapters and how complete it was.</summary>
/// <param name="Snapshots">Adapters read from the available views.</param>
/// <param name="Completeness">Which views were read successfully.</param>
/// <param name="Error">Exception type name of the primary read failure, if any.</param>
public sealed record AdapterEnumeration(
    IReadOnlyList<AdapterSnapshot> Snapshots,
    AdapterEnumerationCompleteness Completeness,
    string? Error = null)
{
    /// <summary>True only when both views were read without error.</summary>
    public bool IsComplete => Completeness == AdapterEnumerationCompleteness.Complete;
}

/// <summary>Enumerates the adapters of the local machine.</summary>
public interface IAdapterCatalog
{
    /// <summary>Returns the adapters the operating system reports, classified, with completeness.</summary>
    ValueTask<AdapterEnumeration> EnumerateAsync(CancellationToken cancellationToken = default);
}
