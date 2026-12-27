// SPDX-License-Identifier: Apache-2.0

using NetDisc.Core.Autostart;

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

public sealed class AutostartManagerTests
{
    private const string Sid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    [Fact]
    public async Task EnableRegistersThroughSchedulerAndConfirmsReadback()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var scheduler = new FakeTaskScheduler();
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: true, exePath);

        Assert.Equal(AutostartOutcome.Completed, result.Outcome);
        Assert.Null(result.Detail);
        var spec = Assert.Single(scheduler.Registered);
        Assert.Equal(exePath, spec.ExecutablePath);
        Assert.Equal("--autostart", spec.Arguments);
        Assert.Equal(Sid, spec.UserId);
        Assert.Equal(2, scheduler.FindCalls);
        Assert.NotNull(scheduler.Current);
        Assert.True(log.Contains("autostart.enabled"));
    }

    [Fact]
    public async Task EnableIsAlreadyInDesiredStateWhenAMatchingTaskExists()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var scheduler = new FakeTaskScheduler { Current = OwnedInfo(exePath) };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: true, exePath);

        Assert.Equal(AutostartOutcome.AlreadyInDesiredState, result.Outcome);
        Assert.Empty(scheduler.Registered);
        Assert.Equal(1, scheduler.FindCalls);
        Assert.Equal(0, scheduler.DeleteCalls);
    }

    [Fact]
    public async Task EnableMatchesTheExecutablePathIgnoringCase()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var scheduler = new FakeTaskScheduler
        {
            Current = OwnedInfo(exePath.ToUpperInvariant()),
        };
        var manager = CreateManager(scheduler, new RecordingLog(), directory);

        var result = await manager.SetEnabledAsync(enabled: true, exePath);

        Assert.Equal(AutostartOutcome.AlreadyInDesiredState, result.Outcome);
        Assert.Empty(scheduler.Registered);
    }

    [Fact]
    public async Task EnableReportsAConflictWithoutOverwritingADifferentTask()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var scheduler = new FakeTaskScheduler { Current = OwnedInfo(exePath, arguments: "--other") };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: true, exePath);

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("task_conflict", result.Detail);
        Assert.Empty(scheduler.Registered);
        Assert.Equal(0, scheduler.DeleteCalls);
        Assert.Equal("--other", scheduler.Current?.Arguments);
        Assert.True(log.Contains("autostart.task_conflict"));
    }

    [Fact]
    public async Task EnableRejectsAPathOutsideTheAllowedRoots()
    {
        using var directory = new TemporaryDirectory();
        using var other = new TemporaryDirectory();
        var exePath = CreateExecutable(other.Path);
        var scheduler = new FakeTaskScheduler();
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: true, exePath);

        Assert.Equal(AutostartOutcome.PathRejected, result.Outcome);
        Assert.Equal("outside_program_files", result.Detail);
        Assert.Equal(0, scheduler.FindCalls);
        Assert.Empty(scheduler.Registered);
        Assert.True(log.Contains("autostart.path_rejected"));
    }

    [Fact]
    public async Task EnableRejectsAMissingExecutable()
    {
        using var directory = new TemporaryDirectory();
        var scheduler = new FakeTaskScheduler();
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: true, Path.Combine(directory.Path, "missing.exe"));

        Assert.Equal(AutostartOutcome.PathRejected, result.Outcome);
        Assert.Equal("file_missing", result.Detail);
        Assert.Equal(0, scheduler.FindCalls);
        Assert.True(log.Contains("autostart.path_rejected"));
    }

    [Fact]
    public async Task EnableReportsUnexpectedFailureWithoutAUserSid()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var scheduler = new FakeTaskScheduler();
        var log = new RecordingLog();
        var manager = new AutostartManager(scheduler, log, [directory.Path], () => null);

        var result = await manager.SetEnabledAsync(enabled: true, exePath);

        Assert.Equal(AutostartOutcome.UnexpectedFailure, result.Outcome);
        Assert.Equal("identity_unavailable", result.Detail);
        Assert.Equal(0, scheduler.FindCalls);
        Assert.True(log.Contains("autostart.identity_unavailable"));
    }

    [Fact]
    public async Task EnableReportsAQueryFailureBeforeRegistering()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var scheduler = new FakeTaskScheduler { FindError = new InvalidOperationException("scheduler unavailable") };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: true, exePath);

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("query_failed", result.Detail);
        Assert.Empty(scheduler.Registered);
        Assert.True(log.Contains("autostart.query_failed"));
    }

    [Fact]
    public async Task EnableReportsASchedulerRegistrationFailure()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var scheduler = new FakeTaskScheduler { RegisterError = new InvalidOperationException("create failed") };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: true, exePath);

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("exception", result.Detail);
        Assert.Single(scheduler.Registered);
        Assert.Equal(0, scheduler.DeleteCalls);
        Assert.True(log.Contains("autostart.enable_failed"));
    }

    [Fact]
    public async Task EnableDeletesTheTaskWhenReadbackDoesNotMatch()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var scheduler = new FakeTaskScheduler { RegistrationResult = _ => null };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: true, exePath);

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("verify", result.Detail);
        Assert.Equal(1, scheduler.DeleteCalls);
        Assert.Null(scheduler.Current);
        Assert.True(log.Contains("autostart.enable_unverified"));
    }

    [Fact]
    public async Task EnableDeletesTheTaskWhenReadbackShowsAnotherDefinition()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var scheduler = new FakeTaskScheduler
        {
            RegistrationResult = spec => OwnedInfo(spec.ExecutablePath, arguments: "--other"),
        };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: true, exePath);

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("verify", result.Detail);
        Assert.Equal(1, scheduler.DeleteCalls);
        Assert.Null(scheduler.Current);
        Assert.True(log.Contains("autostart.enable_unverified"));
    }

    [Fact]
    public async Task EnableReportsCleanupFailureWhenTheTaskCannotBeRemoved()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var scheduler = new FakeTaskScheduler
        {
            RegistrationResult = spec => OwnedInfo(spec.ExecutablePath, arguments: "--other"),
            DeleteLeavesTask = true,
        };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: true, exePath);

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("verify_cleanup_failed", result.Detail);
        Assert.Equal(1, scheduler.DeleteCalls);
        Assert.NotNull(scheduler.Current);
        Assert.True(log.Contains("autostart.cleanup_failed"));
    }

    [Fact]
    public async Task DisableDeletesTheMatchingTaskAndConfirmsRemoval()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var scheduler = new FakeTaskScheduler { Current = OwnedInfo(exePath) };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: false, executablePath: null);

        Assert.Equal(AutostartOutcome.Completed, result.Outcome);
        Assert.Equal(1, scheduler.DeleteCalls);
        Assert.Equal(2, scheduler.FindCalls);
        Assert.Null(scheduler.Current);
        Assert.True(log.Contains("autostart.disabled"));
    }

    [Fact]
    public async Task DisableIsAlreadyInDesiredStateWhenNoTaskExists()
    {
        using var directory = new TemporaryDirectory();
        var scheduler = new FakeTaskScheduler();
        var manager = CreateManager(scheduler, new RecordingLog(), directory);

        var result = await manager.SetEnabledAsync(enabled: false, executablePath: null);

        Assert.Equal(AutostartOutcome.AlreadyInDesiredState, result.Outcome);
        Assert.Equal(0, scheduler.DeleteCalls);
        Assert.Equal(1, scheduler.FindCalls);
    }

    [Theory]
    [InlineData("--other", 1, 3)]
    [InlineData("--autostart", 0, 3)]
    [InlineData("--autostart", 1, 1)]
    public async Task DisableReportsAConflictWithoutDeletingADifferentTask(string arguments, int runLevel, int logonType)
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var different = OwnedInfo(exePath, arguments: arguments) with
        {
            RunLevel = runLevel,
            LogonType = logonType,
        };
        var scheduler = new FakeTaskScheduler { Current = different };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: false, executablePath: null);

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("task_conflict", result.Detail);
        Assert.Equal(0, scheduler.DeleteCalls);
        Assert.Same(different, scheduler.Current);
        Assert.True(log.Contains("autostart.task_conflict"));
    }

    [Fact]
    public async Task DisableReportsAConflictForATaskOutsideTheAllowedRoots()
    {
        using var directory = new TemporaryDirectory();
        var scheduler = new FakeTaskScheduler
        {
            Current = OwnedInfo(Path.Combine(Path.GetTempPath(), "NetDiscTray.exe")),
        };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: false, executablePath: null);

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("task_conflict", result.Detail);
        Assert.Equal(0, scheduler.DeleteCalls);
        Assert.True(log.Contains("autostart.task_conflict"));
    }

    [Fact]
    public async Task DisableDeletesAnOwnedTaskAtAFormerProgramFilesPath()
    {
        using var first = new TemporaryDirectory();
        using var second = new TemporaryDirectory();
        var scheduler = new FakeTaskScheduler
        {
            Current = OwnedInfo(Path.Combine(second.Path, "NetDiscTray.exe")),
        };
        var manager = new AutostartManager(scheduler, new RecordingLog(), [first.Path, second.Path], () => Sid);

        var result = await manager.SetEnabledAsync(enabled: false, executablePath: null);

        Assert.Equal(AutostartOutcome.Completed, result.Outcome);
        Assert.Equal(1, scheduler.DeleteCalls);
        Assert.Null(scheduler.Current);
    }

    [Fact]
    public async Task DisableReportsUnexpectedFailureWithoutAUserSidWhenATaskExists()
    {
        using var directory = new TemporaryDirectory();
        var scheduler = new FakeTaskScheduler { Current = OwnedInfo(CreateExecutable(directory.Path)) };
        var log = new RecordingLog();
        var manager = new AutostartManager(scheduler, log, [directory.Path], () => null);

        var result = await manager.SetEnabledAsync(enabled: false, executablePath: null);

        Assert.Equal(AutostartOutcome.UnexpectedFailure, result.Outcome);
        Assert.Equal("identity_unavailable", result.Detail);
        Assert.Equal(0, scheduler.DeleteCalls);
        Assert.NotNull(scheduler.Current);
    }

    [Fact]
    public async Task DisableReportsASchedulerDeleteFailure()
    {
        using var directory = new TemporaryDirectory();
        var scheduler = new FakeTaskScheduler
        {
            Current = OwnedInfo(CreateExecutable(directory.Path)),
            DeleteError = new InvalidOperationException("delete failed"),
        };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: false, executablePath: null);

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("exception", result.Detail);
        Assert.Equal(1, scheduler.DeleteCalls);
        Assert.NotNull(scheduler.Current);
        Assert.True(log.Contains("autostart.disable_failed"));
    }

    [Fact]
    public async Task DisableReportsAnUnverifiedDelete()
    {
        using var directory = new TemporaryDirectory();
        var scheduler = new FakeTaskScheduler
        {
            Current = OwnedInfo(CreateExecutable(directory.Path)),
            DeleteLeavesTask = true,
        };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: false, executablePath: null);

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("verify", result.Detail);
        Assert.NotNull(scheduler.Current);
        Assert.True(log.Contains("autostart.disable_unverified"));
    }

    [Fact]
    public async Task DisableReportsAQueryFailure()
    {
        using var directory = new TemporaryDirectory();
        var scheduler = new FakeTaskScheduler { FindError = new InvalidOperationException("query failed") };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var result = await manager.SetEnabledAsync(enabled: false, executablePath: null);

        Assert.Equal(AutostartOutcome.CommandFailed, result.Outcome);
        Assert.Equal("query_failed", result.Detail);
        Assert.Equal(0, scheduler.DeleteCalls);
        Assert.True(log.Contains("autostart.query_failed"));
    }

    [Fact]
    public async Task IsEnabledFollowsTaskPresence()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var scheduler = new FakeTaskScheduler();
        var manager = CreateManager(scheduler, new RecordingLog(), directory);

        Assert.False(await manager.IsEnabledAsync());
        scheduler.Current = OwnedInfo(exePath);
        Assert.True(await manager.IsEnabledAsync());
    }

    [Fact]
    public async Task IsEnabledReturnsFalseAndLogsWhenTheQueryFails()
    {
        using var directory = new TemporaryDirectory();
        var scheduler = new FakeTaskScheduler { FindError = new InvalidOperationException("query failed") };
        var log = new RecordingLog();
        var manager = CreateManager(scheduler, log, directory);

        var enabled = await manager.IsEnabledAsync();

        Assert.False(enabled);
        Assert.True(log.Contains("autostart.query_failed"));
    }

    [Fact]
    public async Task SetEnabledHonorsCancellation()
    {
        using var directory = new TemporaryDirectory();
        var exePath = CreateExecutable(directory.Path);
        var scheduler = new FakeTaskScheduler();
        var manager = CreateManager(scheduler, new RecordingLog(), directory);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manager.SetEnabledAsync(enabled: true, exePath, cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manager.IsEnabledAsync(cancellation.Token));
        Assert.Equal(0, scheduler.FindCalls);
    }

    private static AutostartManager CreateManager(
        FakeTaskScheduler scheduler,
        RecordingLog log,
        TemporaryDirectory directory) =>
        new(scheduler, log, [directory.Path], () => Sid);

    private static ScheduledTaskInfo OwnedInfo(string exePath, string arguments = "--autostart") =>
        new(
            exePath,
            arguments,
            ScheduledTaskContract.RunLevelHighest,
            ScheduledTaskContract.LogonTypeInteractiveToken,
            Sid,
            ActionCount: 1,
            TriggerCount: 1,
            ScheduledTaskContract.LogonTriggerType);

    private static string CreateExecutable(string directory)
    {
        var path = Path.Combine(directory, "NetDiscTray.exe");
        File.WriteAllText(path, "not a real executable");
        return path;
    }

    private sealed class FakeTaskScheduler : ITaskScheduler
    {
        public ScheduledTaskInfo? Current { get; set; }

        public List<ScheduledTaskSpec> Registered { get; } = new();

        public int FindCalls { get; private set; }

        public int DeleteCalls { get; private set; }

        public Exception? FindError { get; set; }

        public Exception? RegisterError { get; set; }

        public Exception? DeleteError { get; set; }

        /// <summary>Result stored by Register; null models a task that is absent on read-back.</summary>
        public Func<ScheduledTaskSpec, ScheduledTaskInfo?>? RegistrationResult { get; set; }

        /// <summary>When true, Delete leaves the task in place to model an unverified delete.</summary>
        public bool DeleteLeavesTask { get; set; }

        public ScheduledTaskInfo? Find(string taskName)
        {
            FindCalls++;

            if (FindError is not null)
            {
                throw FindError;
            }

            return Current;
        }

        public void Register(string taskName, ScheduledTaskSpec spec)
        {
            Registered.Add(spec);

            if (RegisterError is not null)
            {
                throw RegisterError;
            }

            Current = RegistrationResult is null ? InfoFrom(spec) : RegistrationResult(spec);
        }

        public void Delete(string taskName)
        {
            DeleteCalls++;

            if (DeleteError is not null)
            {
                throw DeleteError;
            }

            if (!DeleteLeavesTask)
            {
                Current = null;
            }
        }

        private static ScheduledTaskInfo InfoFrom(ScheduledTaskSpec spec) =>
            new(
                spec.ExecutablePath,
                spec.Arguments,
                ScheduledTaskContract.RunLevelHighest,
                ScheduledTaskContract.LogonTypeInteractiveToken,
                spec.UserId,
                ActionCount: 1,
                TriggerCount: 1,
                ScheduledTaskContract.LogonTriggerType);
    }
}
