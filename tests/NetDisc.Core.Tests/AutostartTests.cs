// SPDX-License-Identifier: Apache-2.0

using System.Xml.Linq;
using NetDisc.Core.Autostart;
using NetDisc.Core.Processes;

namespace NetDisc.Core.Tests;

public sealed class ExecutablePathPolicyTests
{
    private static readonly string[] Roots = [Win("C:", "Program Files"), Win("C:", "Program Files (x86)")];

    [Theory]
    [InlineData("C:/Program Files/NetDiscTray/NetDiscTray.exe")]
    [InlineData("C:/Program Files (x86)/NetDiscTray/NetDiscTray.exe")]
    [InlineData("c:/program files/netdisctray/netdisctray.EXE")]
    public void AllowsExecutablesInsideAnAllowedRoot(string path)
    {
        Assert.True(ExecutablePathPolicy.Validate(path, Roots).IsAllowed);
    }

    [Theory]
    [InlineData("C:/Users/alice/NetDiscTray.exe", "outside_program_files")]
    [InlineData("C:/Program FilesEvil/NetDiscTray.exe", "outside_program_files")]
    [InlineData("C:/Program Files/../Users/alice/NetDiscTray.exe", "outside_program_files")]
    [InlineData("C:/ProgramData/NetDiscTray/NetDiscTray.exe", "outside_program_files")]
    [InlineData("D:/NetDiscTray/NetDiscTray.exe", "outside_program_files")]
    [InlineData("C:/Program Files/NetDiscTray/NetDiscTray.dll", "not_an_executable")]
    [InlineData("C:/Program Files/NetDiscTray/", "not_an_executable")]
    [InlineData("NetDiscTray.exe", "not_fully_qualified")]
    public void RejectsPathsOutsideTheAllowedRootsOrWithoutExeExtension(string path, string expectedReason)
    {
        var validation = ExecutablePathPolicy.Validate(path, Roots);

        Assert.False(validation.IsAllowed);
        Assert.Equal(expectedReason, validation.Reason);
    }

    [Fact]
    public void RejectsPathsWithQuotesOrControlCharacters()
    {
        var withQuote = Win("C:", "Program Files") + Path.DirectorySeparatorChar + "Bad\"Name.exe";
        var withNewline = Win("C:", "Program Files") + Path.DirectorySeparatorChar + "Bad\nName.exe";

        Assert.Equal("invalid_characters", ExecutablePathPolicy.Validate(withQuote, Roots).Reason);
        Assert.Equal("invalid_characters", ExecutablePathPolicy.Validate(withNewline, Roots).Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void RejectsEmptyPaths(string? path)
    {
        var validation = ExecutablePathPolicy.Validate(path, Roots);

        Assert.False(validation.IsAllowed);
        Assert.Equal("empty", validation.Reason);
    }

    [Fact]
    public void EmptyRootListRejectsEverything()
    {
        var validation = ExecutablePathPolicy.Validate("C:/Program Files/NetDiscTray/NetDiscTray.exe", []);

        Assert.False(validation.IsAllowed);
        Assert.Equal("outside_program_files", validation.Reason);
    }

    [Fact]
    public void DefaultRootsAreTheProgramFilesFolders()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.NotEmpty(programFiles);

        var allowed = Path.Combine(programFiles, "NetDiscTray", "NetDiscTray.exe");
        var rejected = Path.Combine(Path.GetTempPath(), "NetDiscTray.exe");

        Assert.True(ExecutablePathPolicy.Validate(allowed).IsAllowed);
        Assert.False(ExecutablePathPolicy.Validate(rejected).IsAllowed);
    }

    private static string Win(params string[] parts) => string.Join(Path.DirectorySeparatorChar, parts);
}

public sealed class LogonTaskXmlTests
{
    private const string Sid = "S-1-5-21-1111111111-2222222222-3333333333-1001";
    private static readonly string ExePath = Win("C:", "Program Files", "NetDiscTray", "NetDiscTray.exe");

    [Fact]
    public void DescribesAHighestPrivilegeLogonTaskWithNoTimeLimit()
    {
        var xml = LogonTaskXml.Build(ExePath, Sid);
        var document = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal("HighestAvailable", document.Descendants(ns + "RunLevel").Single().Value);
        Assert.Equal("InteractiveToken", document.Descendants(ns + "LogonType").Single().Value);
        Assert.Equal(Sid, document.Descendants(ns + "UserId").Single().Value);
        Assert.Equal("true", document.Descendants(ns + "LogonTrigger").Elements(ns + "Enabled").Single().Value);
        Assert.Equal("PT0S", document.Descendants(ns + "ExecutionTimeLimit").Single().Value);
        Assert.Equal("IgnoreNew", document.Descendants(ns + "MultipleInstancesPolicy").Single().Value);
        Assert.Equal("false", document.Descendants(ns + "DisallowStartIfOnBatteries").Single().Value);
        Assert.Equal("false", document.Descendants(ns + "StopIfGoingOnBatteries").Single().Value);
        Assert.Equal(ExePath, StripQuotes(document.Descendants(ns + "Command").Single().Value));
        Assert.Equal("--autostart", document.Descendants(ns + "Arguments").Single().Value);
    }

    [Fact]
    public void EscapesXmlCharactersInThePath()
    {
        var path = Win("C:", "Program Files", "A & B <x>", "NetDiscTray.exe");

        var xml = LogonTaskXml.Build(path, Sid);

        var command = XDocument.Parse(xml)
            .Descendants(XName.Get("Command", "http://schemas.microsoft.com/windows/2004/02/mit/task"))
            .Single()
            .Value;

        Assert.Equal(path, StripQuotes(command));
    }

    [Fact]
    public void DeclaresUtf16BecauseTaskSchedulerReadsThatEncoding()
    {
        var xml = LogonTaskXml.Build(ExePath, Sid);

        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"UTF-16\"?>", xml, StringComparison.Ordinal);
    }

    private static string StripQuotes(string value) =>
        value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;

    private static string Win(params string[] parts) => string.Join(Path.DirectorySeparatorChar, parts);
}

public sealed class AutostartManagerTests
{
    private const string Sid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    [Fact]
    public async Task EnableWritesTheXmlRunsSchtasksAndRemovesTheTempFile()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var xmlPath = Path.Combine(directory.Path, "autostart-task.xml");
        var log = new RecordingLog();
        var state = new TaskState();
        var runner = new FakeProcessRunner(new FakeCatalog()) { Behaviour = state.Handle() };
        var manager = new AutostartManager(runner, log, directory.Path, [directory.Path], () => Sid);

        var result = await manager.SetEnabledAsync(enabled: true, exePath);

        Assert.Equal(AutostartOutcome.Completed, result.Outcome);
        Assert.Equal(
            [
                ("schtasks.exe", new[] { "/Query", "/TN", AutostartManager.TaskName }),
                ("schtasks.exe", new[] { "/Create", "/TN", AutostartManager.TaskName, "/XML", xmlPath, "/F" }),
                ("schtasks.exe", new[] { "/Query", "/TN", AutostartManager.TaskName }),
            ],
            runner.Calls.Select(call => (call.FileName, call.Arguments)).ToArray());
        Assert.NotNull(state.CapturedXml);
        Assert.Contains(Sid, state.CapturedXml, StringComparison.Ordinal);
        Assert.Contains(exePath, state.CapturedXml, StringComparison.Ordinal);
        Assert.False(File.Exists(xmlPath));
        Assert.True(log.Contains("autostart.enabled"));
    }

    [Fact]
    public async Task EnableIsAlreadyInDesiredStateWhenTheTaskExists()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var state = new TaskState { Exists = true };
        var runner = new FakeProcessRunner(new FakeCatalog()) { Behaviour = state.Handle() };
        var manager = new AutostartManager(runner, log, directory.Path, [directory.Path], () => Sid);

        var result = await manager.SetEnabledAsync(enabled: true, CreateExecutable(directory.Path));

        Assert.Equal(AutostartOutcome.AlreadyInDesiredState, result.Outcome);
        Assert.Single(runner.Calls);
        Assert.Equal("/Query", runner.Calls[0].Arguments[0]);
    }

    [Fact]
    public async Task EnableRejectsAPathOutsideTheAllowedRoots()
    {
        using var directory = new TemporaryDirectory();
        using var other = new TemporaryDirectory();
        var exePath = CreateExecutable(other.Path);
        var log = new RecordingLog();
        var runner = new FakeProcessRunner(new FakeCatalog()) { Result = new ProcessResult(1, string.Empty, string.Empty, TimedOut: false) };
        var manager = new AutostartManager(runner, log, directory.Path, [directory.Path], () => Sid);

        var result = await manager.SetEnabledAsync(enabled: true, exePath);

        Assert.Equal(AutostartOutcome.PathRejected, result.Outcome);
        Assert.Equal("outside_program_files", result.Detail);
        Assert.Equal("/Query", runner.Calls.Single().Arguments[0]);
        Assert.True(log.Contains("autostart.path_rejected"));
        Assert.False(File.Exists(Path.Combine(directory.Path, "autostart-task.xml")));
    }

    [Fact]
    public async Task EnableRejectsAMissingExecutable()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var runner = new FakeProcessRunner(new FakeCatalog()) { Result = new ProcessResult(1, string.Empty, string.Empty, TimedOut: false) };
        var manager = new AutostartManager(runner, log, directory.Path, [directory.Path], () => Sid);

        var result = await manager.SetEnabledAsync(enabled: true, Path.Combine(directory.Path, "missing.exe"));

        Assert.Equal(AutostartOutcome.PathRejected, result.Outcome);
        Assert.Equal("file_missing", result.Detail);
        Assert.Single(runner.Calls);
        Assert.True(log.Contains("autostart.path_rejected"));
    }

    [Fact]
    public async Task EnableReportsARejectedTaskAndDeletesTheTempFile()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var state = new TaskState { CreateExitCode = 1 };
        var runner = new FakeProcessRunner(new FakeCatalog()) { Behaviour = state.Handle() };
        var manager = new AutostartManager(runner, log, directory.Path, [directory.Path], () => Sid);

        var result = await manager.SetEnabledAsync(enabled: true, CreateExecutable(directory.Path));

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("register_1", result.Detail);
        Assert.True(log.Contains("autostart.enable_failed"));
        Assert.False(File.Exists(Path.Combine(directory.Path, "autostart-task.xml")));
    }

    [Fact]
    public async Task EnableReportsAVerificationFailureWhenTheTaskDoesNotReadBack()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var state = new TaskState { QueryIgnoresCreate = true };
        var runner = new FakeProcessRunner(new FakeCatalog()) { Behaviour = state.Handle() };
        var manager = new AutostartManager(runner, log, directory.Path, [directory.Path], () => Sid);

        var result = await manager.SetEnabledAsync(enabled: true, CreateExecutable(directory.Path));

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("verify", result.Detail);
        Assert.True(log.Contains("autostart.enable_unverified"));
    }

    [Fact]
    public async Task EnableReportsUnexpectedFailureWithoutAUserSid()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var runner = new FakeProcessRunner(new FakeCatalog()) { Result = new ProcessResult(1, string.Empty, string.Empty, TimedOut: false) };
        var manager = new AutostartManager(runner, log, directory.Path, [directory.Path], () => null);

        var result = await manager.SetEnabledAsync(enabled: true, CreateExecutable(directory.Path));

        Assert.Equal(AutostartOutcome.UnexpectedFailure, result.Outcome);
        Assert.Equal("identity_unavailable", result.Detail);
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task DisableDeletesTheTaskAndConfirmsItIsGone()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var state = new TaskState { Exists = true };
        var runner = new FakeProcessRunner(new FakeCatalog()) { Behaviour = state.Handle() };
        var manager = new AutostartManager(runner, log, directory.Path, [directory.Path], () => Sid);

        var result = await manager.SetEnabledAsync(enabled: false, executablePath: null);

        Assert.Equal(AutostartOutcome.Completed, result.Outcome);
        Assert.Equal(
            ["/Query", "/Delete", "/Query"],
            runner.Calls.Select(call => call.Arguments[0]).ToArray());
        Assert.All(runner.Calls, call => Assert.Equal("schtasks.exe", call.FileName));
        Assert.Equal(["/Delete", "/TN", AutostartManager.TaskName, "/F"], runner.Calls[1].Arguments);
        Assert.True(log.Contains("autostart.disabled"));
    }

    [Fact]
    public async Task DisableReportsARejectedDelete()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var state = new TaskState { Exists = true, DeleteExitCode = 1 };
        var runner = new FakeProcessRunner(new FakeCatalog()) { Behaviour = state.Handle() };
        var manager = new AutostartManager(runner, log, directory.Path, [directory.Path], () => Sid);

        var result = await manager.SetEnabledAsync(enabled: false, executablePath: null);

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("delete_1", result.Detail);
        Assert.True(log.Contains("autostart.disable_failed"));
    }

    [Fact]
    public async Task DisableIsAlreadyInDesiredStateWhenNoTaskExists()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var state = new TaskState();
        var runner = new FakeProcessRunner(new FakeCatalog()) { Behaviour = state.Handle() };
        var manager = new AutostartManager(runner, log, directory.Path, [directory.Path], () => Sid);

        var result = await manager.SetEnabledAsync(enabled: false, executablePath: null);

        Assert.Equal(AutostartOutcome.AlreadyInDesiredState, result.Outcome);
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task IsEnabledFollowsTheQueryExitCode()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var state = new TaskState();
        var runner = new FakeProcessRunner(new FakeCatalog()) { Behaviour = state.Handle() };
        var manager = new AutostartManager(runner, log, directory.Path, [directory.Path], () => Sid);

        Assert.False(await manager.IsEnabledAsync());
        state.Exists = true;
        Assert.True(await manager.IsEnabledAsync());
    }

    private static string CreateExecutable(string directory)
    {
        var path = Path.Combine(directory, "NetDiscTray.exe");
        File.WriteAllText(path, "not a real executable");
        return path;
    }

    /// <summary>Models Task Scheduler: the task exists flag flips on Create and Delete.</summary>
    private sealed class TaskState
    {
        public bool Exists { get; set; }

        public int CreateExitCode { get; set; }

        public int DeleteExitCode { get; set; }

        public bool QueryIgnoresCreate { get; set; }

        public string? CapturedXml { get; private set; }

        public Func<string, string[], ProcessResult> Handle() => (fileName, args) =>
        {
            if (!string.Equals(fileName, "schtasks.exe", StringComparison.Ordinal))
            {
                return new ProcessResult(1, string.Empty, "unexpected executable", TimedOut: false);
            }

            switch (args[0])
            {
                case "/Query":
                    return new ProcessResult(Exists ? 0 : 1, string.Empty, string.Empty, TimedOut: false);

                case "/Create":
                    if (args.Length != 6 || args[1] != "/TN" || args[3] != "/XML" || args[5] != "/F")
                    {
                        return new ProcessResult(1, string.Empty, "bad arguments", TimedOut: false);
                    }

                    CapturedXml = File.Exists(args[4]) ? File.ReadAllText(args[4]) : null;

                    if (CreateExitCode == 0 && !QueryIgnoresCreate)
                    {
                        Exists = true;
                    }

                    return new ProcessResult(CreateExitCode, string.Empty, string.Empty, TimedOut: false);

                case "/Delete":
                    if (DeleteExitCode == 0)
                    {
                        Exists = false;
                    }

                    return new ProcessResult(DeleteExitCode, string.Empty, string.Empty, TimedOut: false);

                default:
                    return new ProcessResult(1, string.Empty, "unknown verb", TimedOut: false);
            }
        };
    }
}
