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

    [Fact]
    public void LogsOnlyAnExceptionsTypeAndHResult()
    {
        var exception = new FileNotFoundException(
            @"Could not find file 'C:\Users\alice\AppData\Local\NetDiscTray\state.json' for alice.",
            @"C:\Users\alice\AppData\Local\NetDiscTray\state.json");

        using (var log = new FileAppLog(_directory))
        {
            log.LogError("test.failed", exception, ("reason", "x"));
        }

        var content = ReadSingleLog();
        Assert.Contains(" exception=FileNotFoundException", content);
        Assert.Contains(" hresult=0x80070002", content);
        Assert.DoesNotContain("message=", content);
        Assert.DoesNotContain("alice", content);
        Assert.DoesNotContain("Users", content);
        Assert.DoesNotContain("state.json", content);
        Assert.DoesNotContain("Could not find", content);
    }

    [Fact]
    public void SanitizesEventNamesKeysAndValuesAgainstInjection()
    {
        using (var log = new FileAppLog(_directory))
        {
            log.LogInfo(
                "test.\r\ninject event=1",
                ("bad key=1", "value with space"),
                ("name", "line1\r\nline2\tend"),
                ("quotes", "\"double\" and 'single'"),
                ("control", "a\u0001b\u007Fc\u202Ed\u2028e"),
                ("empty", string.Empty),
                ("equals", "a=b"),
                ("localized", "\u4EE5\u592A\u7F51"));
        }

        var content = ReadSingleLog();
        var body = content.TrimEnd('\r', '\n');
        Assert.DoesNotContain('\r', body);
        Assert.DoesNotContain('\n', body);
        Assert.All(body, character => Assert.False(char.IsControl(character)));

        var tokens = body.Split(' ');
        Assert.Equal(10, tokens.Length);
        Assert.Equal("INFO", tokens[1]);
        Assert.Equal("test.__inject_event_1", tokens[2]);
        Assert.Equal("bad_key_1=value_with_space", tokens[3]);
        Assert.Equal("name=line1__line2_end", tokens[4]);
        Assert.Equal("quotes=_double__and__single_", tokens[5]);
        Assert.Equal("control=a_b_c_d_e", tokens[6]);
        Assert.Equal("empty=-", tokens[7]);
        Assert.Equal("equals=a_b", tokens[8]);
        Assert.Equal("localized=\u4EE5\u592A\u7F51", tokens[9]);

        foreach (var token in tokens.Skip(3))
        {
            Assert.Equal(1, token.Count(character => character == '='));
        }
    }

    private string ReadSingleLog()
    {
        var path = Assert.Single(Directory.GetFiles(_directory, "netdisc-*.log"));
        return File.ReadAllText(path);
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
