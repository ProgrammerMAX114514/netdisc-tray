// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NetDisc.Core.Adapters;

namespace NetDisc.Core.Diagnostics;

/// <summary>One adapter as reported by the read-only selftest.</summary>
public sealed record SelfTestAdapter(
    [property: JsonPropertyName("interface_id")] string InterfaceId,
    [property: JsonPropertyName("connection_name")] string ConnectionName,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("interface_type")] string InterfaceType,
    [property: JsonPropertyName("pnp_device_id")] string? PnpDeviceId,
    [property: JsonPropertyName("physical_adapter")] bool? PhysicalAdapter,
    [property: JsonPropertyName("is_enabled")] bool? IsEnabled,
    [property: JsonPropertyName("include")] bool Include,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("confidence")] string Confidence);

/// <summary>Result document produced by the selftest.</summary>
public sealed record SelfTestReport(
    [property: JsonPropertyName("generated_utc")] string GeneratedUtc,
    [property: JsonPropertyName("observation")] string Observation,
    [property: JsonPropertyName("observation_error")] string? ObservationError,
    [property: JsonPropertyName("adapter_count")] int AdapterCount,
    [property: JsonPropertyName("included_count")] int IncludedCount,
    [property: JsonPropertyName("adapters")] IReadOnlyList<SelfTestAdapter> Adapters);

/// <summary>Exit codes of the selftest tool, kept stable for CI.</summary>
public enum SelfTestExitCode
{
    /// <summary>Enumeration and classification succeeded.</summary>
    Success = 0,

    /// <summary>The adapter list could not be read.</summary>
    EnumerationFailed = 2,

    /// <summary>A physical adapter was required but none was found.</summary>
    NoPhysicalAdapter = 3,

    /// <summary>An unexpected exception escaped.</summary>
    UnexpectedFailure = 4,
}

/// <summary>
/// Read-only diagnostics: enumerates adapters, classifies them and serialises
/// the result. It never changes network state, which is what makes it safe to
/// run on a hosted CI runner.
/// </summary>
public static class SelfTestRunner
{
    /// <summary>Value of <see cref="SelfTestReport.Observation"/> for a complete read.</summary>
    public const string ObservationComplete = "complete";

    /// <summary>Value of <see cref="SelfTestReport.Observation"/> for an incomplete read.</summary>
    public const string ObservationIncomplete = "incomplete";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>Builds the report from the local machine.</summary>
    public static async Task<SelfTestReport> RunAsync(IAdapterCatalog catalog, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var enumeration = await catalog.EnumerateAsync(cancellationToken).ConfigureAwait(false);
        return Build(enumeration);
    }

    /// <summary>Builds a report from an enumeration and its completeness.</summary>
    public static SelfTestReport Build(AdapterEnumeration enumeration)
    {
        ArgumentNullException.ThrowIfNull(enumeration);

        var snapshots = enumeration.Snapshots;
        var adapters = new List<SelfTestAdapter>(snapshots.Count);
        var included = 0;

        foreach (var snapshot in snapshots)
        {
            if (snapshot.Classification.Include)
            {
                included++;
            }

            adapters.Add(new SelfTestAdapter(
                snapshot.Facts.InterfaceId,
                snapshot.Facts.ConnectionName,
                snapshot.Facts.Description,
                snapshot.Facts.InterfaceType.ToString(),
                snapshot.Facts.PnpDeviceId,
                snapshot.Facts.PhysicalAdapter,
                ToNullableEnabled(snapshot.EnabledState),
                snapshot.Classification.Include,
                snapshot.Classification.Reason.ToString(),
                snapshot.Classification.Confidence.ToString()));
        }

        return new SelfTestReport(
            DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            enumeration.IsComplete ? ObservationComplete : ObservationIncomplete,
            enumeration.Error,
            adapters.Count,
            included,
            adapters);
    }

    /// <summary>Writes the human readable summary and the optional JSON document.</summary>
    public static void Write(SelfTestReport report, TextWriter output, string? jsonPath)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(output);

        output.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"adapters={report.AdapterCount} included={report.IncludedCount} observation={report.Observation}"));

        foreach (var adapter in report.Adapters)
        {
            output.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {(adapter.Include ? "keep" : "skip")} name=\"{adapter.ConnectionName}\" " +
                    $"type={adapter.InterfaceType} enabled={FormatEnabled(adapter.IsEnabled)} " +
                    $"reason={adapter.Reason} confidence={adapter.Confidence}"));
        }

        if (string.IsNullOrWhiteSpace(jsonPath))
        {
            return;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(jsonPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(jsonPath, JsonSerializer.Serialize(report, SerializerOptions), new UTF8Encoding(false));
    }

    private static bool? ToNullableEnabled(AdapterEnabledState state) => state switch
    {
        AdapterEnabledState.Enabled => true,
        AdapterEnabledState.Disabled => false,
        _ => null,
    };

    private static string FormatEnabled(bool? enabled) => enabled switch
    {
        true => "true",
        false => "false",
        _ => "unknown",
    };
}
