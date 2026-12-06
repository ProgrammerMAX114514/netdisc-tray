// SPDX-License-Identifier: Apache-2.0

using NetDisc.Core.Logging;

namespace NetDisc.Core.Tests;

public sealed class FileAppLogTests : IDisposable
{
    private const long MaxBytesPerFile = 1024 * 1024;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "netdisc-log-test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ArchivesTheDailyFileInsteadOfGrowingItWithoutLimit()
    {
        var payload = new string('x', 200);

        using (var log = new FileAppLog(_directory))
        {
            for (var index = 0; index < 10000; index++)
            {
                log.LogInfo("test.line", ("index", index), ("payload", payload));
            }
        }

        var files = Directory
            .GetFiles(_directory, "netdisc-*.log")
            .Select(path => Path.GetFileName(path)!)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        // One archive plus the file currently being written. A second rotation
        // replaces the archive rather than adding a third file, so the count is
        // bounded regardless of how much is logged.
        Assert.Equal(2, files.Length);
        Assert.Contains(files, name => name.EndsWith(".1.log", StringComparison.Ordinal));

        foreach (var name in files)
        {
            var length = new FileInfo(Path.Combine(_directory, name)).Length;

            // The size check runs before a write, so a file may exceed the cap
            // by at most one line.
            Assert.True(length <= MaxBytesPerFile + 4096, $"{name} is {length} bytes");
            Assert.True(length > 0, $"{name} is empty");
        }
    }

    [Fact]
    public void WritesUtf8WithoutAByteOrderMark()
    {
        using (var log = new FileAppLog(_directory))
        {
            log.LogInfo("test.single");
        }

        var path = Assert.Single(Directory.GetFiles(_directory, "netdisc-*.log"));
        var firstBytes = new byte[3];
        using var stream = File.OpenRead(path);
        var read = stream.Read(firstBytes, 0, firstBytes.Length);

        Assert.True(read > 0);
        Assert.NotEqual(0xEF, firstBytes[0]);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
