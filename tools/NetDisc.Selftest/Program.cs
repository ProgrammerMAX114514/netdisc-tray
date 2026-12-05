// SPDX-License-Identifier: Apache-2.0

using System.Net.NetworkInformation;
using NetDisc.Core.Adapters;
using NetDisc.Core.Diagnostics;

var jsonPath = ReadOption(args, "--json");
var requirePhysical = Array.Exists(
    args,
    argument => string.Equals(argument, "--require-physical", StringComparison.OrdinalIgnoreCase));

try
{
    var report = await SelfTestRunner.RunAsync(new WindowsAdapterCatalog()).ConfigureAwait(false);
    SelfTestRunner.Write(report, Console.Out, jsonPath);

    if (requirePhysical && !report.Adapters.Any(adapter => adapter.Include && adapter.Confidence == "High"))
    {
        Console.Error.WriteLine("no physical adapter with high confidence was found");
        return (int)SelfTestExitCode.NoPhysicalAdapter;
    }

    return (int)SelfTestExitCode.Success;
}
catch (NetworkInformationException exception)
{
    Console.Error.WriteLine($"adapter enumeration failed: {exception.Message}");
    return (int)SelfTestExitCode.EnumerationFailed;
}
catch (Exception exception) when (exception is not OutOfMemoryException)
{
    Console.Error.WriteLine($"selftest failed: {exception.GetType().Name}: {exception.Message}");
    return (int)SelfTestExitCode.UnexpectedFailure;
}

static string? ReadOption(string[] arguments, string name)
{
    for (var index = 0; index < arguments.Length; index++)
    {
        if (string.Equals(arguments[index], name, StringComparison.OrdinalIgnoreCase)
            && index + 1 < arguments.Length)
        {
            return arguments[index + 1];
        }
    }

    return null;
}
