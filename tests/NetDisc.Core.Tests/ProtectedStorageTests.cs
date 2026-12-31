// SPDX-License-Identifier: Apache-2.0

using NetDisc.Core.Storage;

namespace NetDisc.Core.Tests;

public sealed class ProtectedStorageTests
{
    private const string ExpectedPath = @"C:\ProgramData\NetDiscTray";

    [Fact]
    public void AcceptsASnapshotMatchingThePolicy()
    {
        Assert.Null(ProtectedStorageLayout.ValidateSnapshot(StorageTestData.Valid(ExpectedPath), ExpectedPath));
    }

    [Fact]
    public void AcceptsSystemAsOwner()
    {
        var snapshot = StorageTestData.Valid(ExpectedPath) with
        {
            OwnerSid = ProtectedStorageLayout.SystemSid,
        };

        Assert.Null(ProtectedStorageLayout.ValidateSnapshot(snapshot, ExpectedPath));
    }

    [Theory]
    [InlineData("not_found")]
    [InlineData("not_a_directory")]
    [InlineData("reparse_point")]
    [InlineData("final_path_mismatch")]
    [InlineData("owner_not_protected")]
    [InlineData("dacl_inherited")]
    [InlineData("dacl_rule_count")]
    [InlineData("dacl_rule_not_allowed")]
    [InlineData("dacl_inherit_flags")]
    [InlineData("dacl_rights")]
    [InlineData("dacl_identity")]
    [InlineData("dacl_duplicate")]
    [InlineData("integrity_label")]
    public void RejectsASnapshotThatBreaksThePolicy(string expectedFailure)
    {
        var snapshot = InvalidSnapshot(expectedFailure);

        Assert.Equal(expectedFailure, ProtectedStorageLayout.ValidateSnapshot(snapshot, ExpectedPath));
    }

    [Fact]
    public void EnsureCreatesAMissingDirectoryAndThenValidatesIt()
    {
        var security = new FakeStorageSecurity(
            StorageTestData.Missing(),
            StorageTestData.Valid(ExpectedPath));

        var result = ProtectedStorageLayout.EnsureDirectory(security, ExpectedPath);

        Assert.True(result.Succeeded);
        Assert.Equal([ExpectedPath], security.CreatedPaths);
    }

    [Fact]
    public void EnsureRejectsAnExistingDirectoryWithoutTakingItOver()
    {
        var invalid = StorageTestData.Valid(ExpectedPath) with
        {
            OwnerSid = "S-1-5-21-1-2-3-1001",
        };
        var security = new FakeStorageSecurity(invalid);

        var result = ProtectedStorageLayout.EnsureDirectory(security, ExpectedPath);

        Assert.False(result.Succeeded);
        Assert.Equal("owner_not_protected", result.Detail);
        Assert.Empty(security.CreatedPaths);
    }

    [Fact]
    public void EnsureRejectsAPreexistingReparsePoint()
    {
        var reparse = StorageTestData.Missing() with
        {
            Exists = true,
            IsDirectory = true,
            IsReparsePoint = true,
        };
        var security = new FakeStorageSecurity(reparse);

        var result = ProtectedStorageLayout.EnsureDirectory(security, ExpectedPath);

        Assert.False(result.Succeeded);
        Assert.Equal("reparse_point", result.Detail);
        Assert.Empty(security.CreatedPaths);
    }

    [Fact]
    public void EnsureRejectsADirectoryThatRacedIntoPlaceWithTheWrongPolicy()
    {
        var invalid = StorageTestData.Valid(ExpectedPath) with
        {
            AccessRulesProtected = false,
        };
        var security = new FakeStorageSecurity(StorageTestData.Missing(), invalid);

        var result = ProtectedStorageLayout.EnsureDirectory(security, ExpectedPath);

        Assert.False(result.Succeeded);
        Assert.Equal("dacl_inherited", result.Detail);
        Assert.Equal([ExpectedPath], security.CreatedPaths);
    }

    [Fact]
    public void EnsureReportsACreateFailure()
    {
        var security = new FakeStorageSecurity(StorageTestData.Missing())
        {
            CreateError = new UnauthorizedAccessException("denied"),
        };

        var result = ProtectedStorageLayout.EnsureDirectory(security, ExpectedPath);

        Assert.False(result.Succeeded);
        Assert.Equal("create_failed:UnauthorizedAccessException", result.Detail);
    }

    [Fact]
    public void NormalizesWin32FinalPathPrefixes()
    {
        Assert.Equal(
            ExpectedPath,
            ProtectedStorageLayout.NormalizeFinalPath(@"\\?\C:\ProgramData\NetDiscTray\"));

        var unc = ProtectedStorageLayout.NormalizeFinalPath(@"\\?\UNC\server\share\NetDiscTray");
        Assert.Equal(@"\\server\share\NetDiscTray", unc);
    }

    [Fact]
    public void AppPathsPointAtProgramDataAndKeepTheLegacyLocation()
    {
        var programData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "NetDiscTray");
        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NetDiscTray");

        Assert.Equal(programData, AppPaths.RootDirectory);
        Assert.Equal(Path.Combine(programData, "logs"), AppPaths.LogDirectory);
        Assert.Equal(Path.Combine(programData, "state.json"), AppPaths.StateFile);
        Assert.Equal(Path.Combine(programData, "legacy"), AppPaths.LegacyBackupDirectory);
        Assert.Equal(local, AppPaths.LegacyRootDirectory);
        Assert.Equal(Path.Combine(local, "state.json"), AppPaths.LegacyStateFile);
    }

    [Fact]
    public void WindowsInspectReportsAMissingPathWithoutCreatingIt()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "missing");
        var security = new WindowsStorageSecurity();

        var snapshot = security.Inspect(path);

        Assert.False(snapshot.Exists);
        Assert.False(Directory.Exists(path));
    }

    private static StorageDirectorySnapshot InvalidSnapshot(string failure)
    {
        var valid = StorageTestData.Valid(ExpectedPath);

        return failure switch
        {
            "not_found" => valid with { Exists = false },
            "not_a_directory" => valid with { IsDirectory = false },
            "reparse_point" => valid with { IsReparsePoint = true },
            "final_path_mismatch" => valid with { FinalPath = @"\\?\C:\Elsewhere\NetDiscTray" },
            "owner_not_protected" => valid with { OwnerSid = "S-1-5-21-1-2-3-1001" },
            "dacl_inherited" => valid with { AccessRulesProtected = false },
            "dacl_rule_count" => valid with { AccessRules = valid.AccessRules.Take(2).ToArray() },
            "dacl_rule_not_allowed" => valid with
            {
                AccessRules = ReplaceRule(valid.AccessRules, 2, rule => rule with { IsAllow = false }),
            },
            "dacl_inherit_flags" => valid with
            {
                AccessRules = ReplaceRule(valid.AccessRules, 2, rule => rule with { ContainerInherit = false }),
            },
            "dacl_rights" => valid with
            {
                AccessRules = ReplaceRule(
                    valid.AccessRules,
                    2,
                    rule => rule with { Rights = ProtectedStorageLayout.FullControlRights }),
            },
            "dacl_identity" => valid with
            {
                AccessRules = ReplaceRule(
                    valid.AccessRules,
                    2,
                    rule => rule with { IdentitySid = "S-1-5-11" }),
            },
            "dacl_duplicate" => valid with
            {
                AccessRules = ReplaceRule(
                    valid.AccessRules,
                    2,
                    rule => rule with
                    {
                        IdentitySid = ProtectedStorageLayout.SystemSid,
                        Rights = ProtectedStorageLayout.FullControlRights,
                    }),
            },
            "integrity_label" => valid with { IntegritySddl = "S:(ML;OICI;NW;;;ME)" },
            _ => throw new ArgumentOutOfRangeException(nameof(failure)),
        };
    }

    private static StorageAccessRule[] ReplaceRule(
        IReadOnlyList<StorageAccessRule> rules,
        int index,
        Func<StorageAccessRule, StorageAccessRule> change)
    {
        var copy = rules.ToArray();
        copy[index] = change(copy[index]);
        return copy;
    }

    private sealed class FakeStorageSecurity : IStorageSecurity
    {
        private readonly Queue<StorageDirectorySnapshot> _snapshots;

        public FakeStorageSecurity(params StorageDirectorySnapshot[] snapshots) =>
            _snapshots = new Queue<StorageDirectorySnapshot>(snapshots);

        public List<string> CreatedPaths { get; } = new();

        public Exception? CreateError { get; init; }

        public StorageDirectorySnapshot Inspect(string path) =>
            _snapshots.Count > 0 ? _snapshots.Dequeue() : StorageTestData.Missing();

        public bool TryCreateDirectory(string path)
        {
            CreatedPaths.Add(path);

            if (CreateError is not null)
            {
                throw CreateError;
            }

            return true;
        }
    }
}
