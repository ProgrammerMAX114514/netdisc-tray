// SPDX-License-Identifier: Apache-2.0

namespace NetDisc.Core.Adapters;

/// <summary>Reason code that explains why an adapter was excluded.</summary>
public enum ExclusionReason
{
    /// <summary>The adapter is included.</summary>
    None = 0,

    /// <summary>Loopback pseudo interface.</summary>
    Loopback,

    /// <summary>Tunnel or encapsulation interface.</summary>
    Tunnel,

    /// <summary>Description matches a known virtual adapter marker.</summary>
    VirtualDescription,

    /// <summary>No PnP device id, so the device cannot be identified.</summary>
    NoPnpDevice,

    /// <summary>PnP enumerator is not PCI, USB or SD.</summary>
    NonPhysicalEnumerator,

    /// <summary>WMI reports PhysicalAdapter as false.</summary>
    NotPhysicalAdapter,

    /// <summary>No hardware address, which software adapters usually lack.</summary>
    NoMacAddress,

    /// <summary>Adapter has no connection name and therefore cannot be addressed.</summary>
    NoConnectionName,
}

/// <summary>How much evidence supports the classification decision.</summary>
public enum AdapterConfidence
{
    /// <summary>Decision is backed by the WMI physical adapter flag.</summary>
    High = 0,

    /// <summary>Decision is inferred without WMI, so the adapter is kept cautiously.</summary>
    Medium,
}

/// <summary>Result of classifying a single adapter.</summary>
/// <param name="Include">True when the adapter takes part in switching.</param>
/// <param name="Reason">Why the adapter was excluded, or <see cref="ExclusionReason.None"/>.</param>
/// <param name="Confidence">Strength of the evidence behind the decision.</param>
public readonly record struct AdapterClassification(
    bool Include,
    ExclusionReason Reason,
    AdapterConfidence Confidence)
{
    /// <summary>Creates an exclusion result.</summary>
    public static AdapterClassification Exclude(ExclusionReason reason) =>
        new(false, reason, AdapterConfidence.High);

    /// <summary>Creates an inclusion result.</summary>
    public static AdapterClassification Keep(AdapterConfidence confidence) =>
        new(true, ExclusionReason.None, confidence);
}
