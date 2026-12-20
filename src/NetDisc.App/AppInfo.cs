// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using NetDisc.Core;

namespace NetDisc.App;

/// <summary>
/// The running build's display version, read from the assembly informational
/// version that <c>Directory.Build.props</c> supplies at build time.
/// </summary>
internal static class AppInfo
{
    public static string Version
    {
        get
        {
            var raw = typeof(AppInfo).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var text = ProductInfo.FormatVersion(raw);
            return text.Length == 0 ? Strings.UnknownVersion : text;
        }
    }
}
