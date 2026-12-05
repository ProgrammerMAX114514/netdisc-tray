// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Threading;

namespace NetDisc.Core.Adapters;

/// <summary>A classified adapter together with its current operational state.</summary>
/// <param name="Facts">Raw facts about the adapter.</param>
/// <param name="IsEnabled">True when the operating system currently has the adapter enabled.</param>
/// <param name="Classification">Classifier decision and evidence level.</param>
public sealed record AdapterSnapshot(
    AdapterFacts Facts,
    bool IsEnabled,
    AdapterClassification Classification);

/// <summary>Enumerates the adapters of the local machine.</summary>
public interface IAdapterCatalog
{
    /// <summary>Returns every adapter the operating system reports, classified.</summary>
    ValueTask<IReadOnlyList<AdapterSnapshot>> EnumerateAsync(CancellationToken cancellationToken = default);
}
