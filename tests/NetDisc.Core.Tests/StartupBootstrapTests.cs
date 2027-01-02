// SPDX-License-Identifier: Apache-2.0

using System.Security;
using NetDisc.Core.Storage;

namespace NetDisc.Core.Tests;

public sealed class StartupBootstrapTests
{
    private const string Root = @"C:\ProgramData\NetDiscTray";
    private const string Logs = @"C:\ProgramData\NetDiscTray\logs";

    [Fact]
    public void PrepareChecksTheRootThenTheLogDirectoryAndReturnsTheLog()
    {
        var security = new ScriptedStorageSecurity
        {
            InspectHandler = path => StorageTestData.Valid(path),
        };
        var factoryDirectories = new List<string>();
        var created = new RecordingLog();

        var result = StartupBootstrap.Prepare(
            security,
            Root,
            Logs,
            directory =>
            {
                factoryDirectories.Add(directory);
                return created;
            });

        Assert.True(result.Succeeded);
        Assert.Same(created, result.Log);
        Assert.Equal(StartupStage.Ready, result.FailedStage);
        Assert.Null(result.Detail);
        Assert.Equal([Root, Logs], security.InspectedPaths);
        Assert.Equal([Logs], factoryDirectories);
    }

    [Fact]
    public void PrepareReportsARejectedRootWithoutCallingTheLogFactory()
    {
        var invalid = StorageTestData.Valid(Root) with
        {
            OwnerSid = "S-1-5-21-1-2-3-1001",
        };
        var security = new ScriptedStorageSecurity
        {
            InspectHandler = _ => invalid,
        };
        var factoryCalls = 0;

        var result = StartupBootstrap.Prepare(
            security,
            Root,
            Logs,
            _ =>
            {
                factoryCalls++;
                return new RecordingLog();
            });

        Assert.False(result.Succeeded);
        Assert.Null(result.Log);
        Assert.Equal(StartupStage.Storage, result.FailedStage);
        Assert.Equal("owner_not_protected", result.Detail);
        Assert.Equal([Root], security.InspectedPaths);
        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public void PrepareReportsARejectedLogDirectoryAfterTheRootPasses()
    {
        var security = new ScriptedStorageSecurity
        {
            InspectHandler = path => path == Root
                ? StorageTestData.Valid(path)
                : StorageTestData.Valid(path) with { AccessRulesProtected = false },
        };
        var factoryCalls = 0;

        var result = StartupBootstrap.Prepare(
            security,
            Root,
            Logs,
            _ =>
            {
                factoryCalls++;
                return new RecordingLog();
            });

        Assert.False(result.Succeeded);
        Assert.Null(result.Log);
        Assert.Equal(StartupStage.Storage, result.FailedStage);
        Assert.Equal("dacl_inherited", result.Detail);
        Assert.Equal([Root, Logs], security.InspectedPaths);
        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public void PrepareContainsUnexpectedExceptionsFromRootPreparation()
    {
        var security = new ScriptedStorageSecurity
        {
            InspectHandler = _ => throw new InvalidOperationException("C:\\Users\\alice\\secret"),
        };
        var factoryCalls = 0;

        var result = StartupBootstrap.Prepare(
            security,
            Root,
            Logs,
            _ =>
            {
                factoryCalls++;
                return new RecordingLog();
            });

        Assert.False(result.Succeeded);
        Assert.Null(result.Log);
        Assert.Equal(StartupStage.Storage, result.FailedStage);
        Assert.Equal("root_failed:InvalidOperationException", result.Detail);
        Assert.DoesNotContain("alice", result.Detail);
        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public void PrepareContainsUnexpectedExceptionsFromLogDirectoryPreparation()
    {
        var security = new ScriptedStorageSecurity
        {
            InspectHandler = path => path == Root
                ? StorageTestData.Valid(path)
                : throw new SecurityException("denied"),
        };
        var factoryCalls = 0;

        var result = StartupBootstrap.Prepare(
            security,
            Root,
            Logs,
            _ =>
            {
                factoryCalls++;
                return new RecordingLog();
            });

        Assert.False(result.Succeeded);
        Assert.Null(result.Log);
        Assert.Equal(StartupStage.Storage, result.FailedStage);
        Assert.Equal("logs_failed:SecurityException", result.Detail);
        Assert.DoesNotContain("denied", result.Detail);
        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public void PrepareReportsAFailingLogFactory()
    {
        var security = new ScriptedStorageSecurity
        {
            InspectHandler = path => StorageTestData.Valid(path),
        };

        var result = StartupBootstrap.Prepare(security, Root, Logs, ThrowingFactory);

        Assert.False(result.Succeeded);
        Assert.Null(result.Log);
        Assert.Equal(StartupStage.Log, result.FailedStage);
        Assert.Equal("log_failed:IOException", result.Detail);
    }

    [Fact]
    public void PrepareTreatsANullLogAsAFailure()
    {
        var security = new ScriptedStorageSecurity
        {
            InspectHandler = path => StorageTestData.Valid(path),
        };
        Func<string, RecordingLog> factory = _ => null!;

        var result = StartupBootstrap.Prepare(security, Root, Logs, factory);

        Assert.False(result.Succeeded);
        Assert.Null(result.Log);
        Assert.Equal(StartupStage.Log, result.FailedStage);
        Assert.Equal("log_failed:null", result.Detail);
    }

    private static RecordingLog ThrowingFactory(string directory) =>
        throw new IOException("disk full");

    private sealed class ScriptedStorageSecurity : IStorageSecurity
    {
        public List<string> InspectedPaths { get; } = new();

        public Func<string, StorageDirectorySnapshot> InspectHandler { get; init; } =
            _ => throw new InvalidOperationException("Inspect handler not configured.");

        public StorageDirectorySnapshot Inspect(string path)
        {
            InspectedPaths.Add(path);
            return InspectHandler(path);
        }

        public bool TryCreateDirectory(string path) =>
            throw new InvalidOperationException("Unexpected directory creation.");
    }
}
