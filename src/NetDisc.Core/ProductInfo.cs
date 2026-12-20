// SPDX-License-Identifier: Apache-2.0

using System;

namespace NetDisc.Core;

/// <summary>
/// Product-wide constants and the display formatting of the build version.
/// </summary>
public static class ProductInfo
{
    private const string DirtySuffix = "-dirty";

    /// <summary>Public repository, shown as the link in the About dialog.</summary>
    public const string RepositoryUrl = "https://github.com/ProgrammerMAX114514/netdisc-tray";

    /// <summary>
    /// Turns the assembly informational version into the text shown to the
    /// user. The SDK appends "+&lt;commit&gt;" (and the build appends
    /// "-dirty" after it when the tree is not clean); the first is dropped and
    /// the second becomes a suffix of the version itself.
    /// </summary>
    /// <returns>The display version, or an empty string when the input is blank.</returns>
    public static string FormatVersion(string? informationalVersion)
    {
        var text = informationalVersion?.Trim();

        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var dirty = text.EndsWith(DirtySuffix, StringComparison.Ordinal);

        if (dirty)
        {
            text = text[..^DirtySuffix.Length];
        }

        var plus = text.IndexOf('+');

        if (plus >= 0)
        {
            text = text[..plus];
        }

        if (text.Length == 0)
        {
            return string.Empty;
        }

        return dirty ? text + DirtySuffix : text;
    }
}
