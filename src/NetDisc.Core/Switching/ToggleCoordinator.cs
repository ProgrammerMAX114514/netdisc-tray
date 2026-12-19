// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NetDisc.Core.Adapters;
using NetDisc.Core.Logging;
using NetDisc.Core.State;

namespace NetDisc.Core.Switching;

/// <summary>
/// Runs one switch operation at a time: picks the adapters, writes the journal
/// before touching anything, switches one adapter after another, and rolls back
/// the adapters already changed when one of them fails.
/// </summary>
/// <remarks>
/// <para>
/// The order matters more than the code. Adapters are recorded in the journal
/// before the first one is disabled, so a process that dies mid-operation leaves
/// behind a record of what it was doing. Without that record the next start
/// cannot tell a machine the tool took offline from a machine the user took
/// offline, and would either leave it offline or enable adapters it never
/// touched.
/// </para>
/// <para>
/// Rollback runs without the caller's cancellation token: a cancelled rollback
/// would leave the machine in the state rollback exists to prevent.
/// </para>
/// </remarks>
public sealed class ToggleCoordinator : IDisposable
{
    private readonly IAdapterCatalog _catalog;
    private readonly IAdapterSwitcher _switcher;
    private readonly StateJournal _journal;
    private readonly IAppLog _log;
    private readonly ISessionProbe? _sessionProbe;
    private readonly bool _allowRemoteSession;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();

    private ToggleState _state = ToggleState.Connected;

    /// <summary>Creates a coordinator.</summary>
    /// <param name="catalog">Adapter source.</param>
    /// <param name="switcher">Adapter switcher.</param>
    /// <param name="journal">State journal.</param>
    /// <param name="log">Application log.</param>
    /// <param name="sessionProbe">
    /// Session source; a null probe reports a local session. Only a disconnect
    /// consults it: disconnecting a remote machine ends the session that would
    /// have to fix it.
    /// </param>
    /// <param name="allowRemoteSession">
    /// True when the user passed the explicit override. It only lifts the
    /// disconnect refusal; reconnect, startup recovery and the forced enable
    /// are always allowed because they restore connectivity.
    /// </param>
    public ToggleCoordinator(
        IAdapterCatalog catalog,
        IAdapterSwitcher switcher,
        StateJournal journal,
        IAppLog log,
        ISessionProbe? sessionProbe = null,
        bool allowRemoteSession = false)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _switcher = switcher ?? throw new ArgumentNullException(nameof(switcher));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _sessionProbe = sessionProbe;
        _allowRemoteSession = allowRemoteSession;
    }

    /// <summary>Current state.</summary>
    public ToggleState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>Disables every physical adapter that is currently enabled.</summary>
    public async Task<ToggleResult> DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (!TryEnter())
        {
            return new ToggleResult(State, ToggleOutcome.Busy, null);
        }

        try
        {
            if (RemoteSessionBlocksDisconnect())
            {
                // Nothing has been touched: the state stays where it was and
                // the journal is not written. Disconnecting from inside a
                // Remote Desktop session would drop the session itself.
                _log.LogWarning("toggle.remote_session_blocked");
                return new ToggleResult(State, ToggleOutcome.RemoteSessionBlocked, "remote session");
            }

            SetState(ToggleState.Disconnecting);

            IReadOnlyList<AdapterSnapshot> snapshots;

            try
            {
                snapshots = await _catalog.EnumerateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _log.LogError("toggle.enumerate_failed", exception);
                SetState(ToggleState.Faulted);
                return new ToggleResult(ToggleState.Faulted, ToggleOutcome.UnexpectedFailure, exception.GetType().Name);
            }

            var targets = SelectTargets(snapshots);

            if (targets.Count == 0)
            {
                _log.LogInfo("toggle.nothing_to_disable");
                SetState(ToggleState.Connected);
                return new ToggleResult(ToggleState.Connected, ToggleOutcome.NothingToDo, "no enabled physical adapter");
            }

            if (!TryWriteJournal(targets))
            {
                // Nothing has been touched yet, so the machine is still online.
                SetState(ToggleState.Faulted);
                return new ToggleResult(ToggleState.Faulted, ToggleOutcome.JournalWriteFailed, null);
            }

            var disabled = new List<SwitchTarget>(targets.Count);

            foreach (var target in targets)
            {
                SwitchResult result;

                try
                {
                    result = await _switcher.SetEnabledAsync(target, enabled: false, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    var rollbackSucceeded = await RollbackAsync(disabled).ConfigureAwait(false);
                    var cancelledBackOnline = rollbackSucceeded
                        && await AllEnabledAsync(targets).ConfigureAwait(false);

                    if (cancelledBackOnline)
                    {
                        _journal.Clear();
                    }

                    SetState(cancelledBackOnline ? ToggleState.Connected : ToggleState.Faulted);
                    throw;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _log.LogError("toggle.disable_failed", exception, ("name", target.ConnectionName));
                    result = new SwitchResult(SwitchOutcome.CommandFailed, null, exception.GetType().Name);
                }

                if (result.Succeeded)
                {
                    disabled.Add(target);
                    continue;
                }

                _log.LogWarning(
                    "toggle.disable_rejected",
                    ("name", target.ConnectionName),
                    ("outcome", result.Outcome.ToString()),
                    ("detail", result.Detail));

                var restored = await RollbackAsync(disabled).ConfigureAwait(false);

                // Rollback reporting success only means the enable commands were
                // accepted. The state has to be read back: a command can report
                // success and leave the device where it was, and the rollback
                // list is empty when the very first adapter is the one that
                // failed, which is the case this check exists for.
                //
                // No cancellation token, for the same reason the rollback takes
                // none: a verification that stops halfway cannot tell a
                // restored machine from a half-restored one, and that answer is
                // what decides whether the journal survives.
                var backOnline = restored
                    && await AllEnabledAsync(targets).ConfigureAwait(false);

                if (backOnline)
                {
                    // The machine is back to the state it was in before the
                    // request, so the journal would describe nothing real.
                    _journal.Clear();
                    SetState(ToggleState.Connected);
                }
                else
                {
                    // At least one target may still be disabled. Keep the
                    // journal, which records every target, so the next start
                    // enables exactly what this operation could have disabled.
                    SetState(ToggleState.Faulted);
                }

                return new ToggleResult(
                    State,
                    backOnline ? ToggleOutcome.RolledBack : ToggleOutcome.PartialFailure,
                    result.Outcome.ToString());
            }

            _log.LogInfo("toggle.disconnected", ("adapters", disabled.Count));
            SetState(ToggleState.Disconnected);
            return new ToggleResult(ToggleState.Disconnected, ToggleOutcome.Completed, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Enables the adapters this tool disabled, as recorded in the journal.
    /// </summary>
    public async Task<ToggleResult> ReconnectAsync(CancellationToken cancellationToken = default)
    {
        if (!TryEnter())
        {
            return new ToggleResult(State, ToggleOutcome.Busy, null);
        }

        try
        {
            SetState(ToggleState.Reconnecting);

            var read = _journal.Read();

            if (read.Status == JournalStatus.Unreadable)
            {
                SetState(ToggleState.Faulted);
                return new ToggleResult(ToggleState.Faulted, ToggleOutcome.UnexpectedFailure, "journal unreadable");
            }

            List<SwitchTarget> targets;

            if (read.Status == JournalStatus.Loaded && read.Document is not null)
            {
                targets = TargetsFromJournal(read.Document);
            }
            else
            {
                // No journal means there is no record of what this tool
                // disabled, and the tool does not guess. Enabling every
                // disabled physical adapter would also undo a disable the user
                // made on purpose, and it would contradict the guarantee the
                // security policy states. The user gets a failure that says so,
                // and can enable the adapter from Windows settings.
                _log.LogWarning("toggle.journal_missing_on_reconnect");
                SetState(ToggleState.Faulted);
                return new ToggleResult(ToggleState.Faulted, ToggleOutcome.JournalMissing, read.Status.ToString());
            }

            if (targets.Count == 0)
            {
                _journal.Clear();
                SetState(ToggleState.Connected);
                return new ToggleResult(ToggleState.Connected, ToggleOutcome.NothingToDo, "no adapter to enable");
            }

            if (!await EnableAllAsync(targets).ConfigureAwait(false))
            {
                SetState(ToggleState.Faulted);
                return new ToggleResult(ToggleState.Faulted, ToggleOutcome.PartialFailure, null);
            }

            _journal.Clear();
            _log.LogInfo("toggle.reconnected", ("adapters", targets.Count));
            SetState(ToggleState.Connected);
            return new ToggleResult(ToggleState.Connected, ToggleOutcome.Completed, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Enables every included physical adapter that is currently disabled and
    /// clears the journal when all of them are confirmed enabled.
    /// </summary>
    /// <remarks>
    /// This is the explicit escape hatch for a machine normal recovery cannot
    /// reach: a missing or unreadable journal, or an adapter the tool never
    /// recorded. It also enables adapters the user disabled outside this tool,
    /// so it is never called implicitly. It runs through the same gate and the
    /// same switcher as a switch; the journal survives unless every target is
    /// verified enabled, because keeping it is what lets the next start retry.
    /// </remarks>
    public async Task<ToggleResult> ForceEnableAllAsync(CancellationToken cancellationToken = default)
    {
        if (!TryEnter())
        {
            return new ToggleResult(State, ToggleOutcome.Busy, null);
        }

        try
        {
            SetState(ToggleState.Reconnecting);

            IReadOnlyList<AdapterSnapshot> snapshots;

            try
            {
                snapshots = await _catalog.EnumerateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _log.LogError("toggle.enumerate_failed", exception);
                SetState(ToggleState.Faulted);
                return new ToggleResult(ToggleState.Faulted, ToggleOutcome.UnexpectedFailure, exception.GetType().Name);
            }

            var targets = new List<SwitchTarget>();

            foreach (var snapshot in snapshots)
            {
                if (snapshot.Classification.Include && !snapshot.IsEnabled)
                {
                    targets.Add(SwitchTarget.From(snapshot));
                }
            }

            if (targets.Count > 0)
            {
                _log.LogWarning("toggle.force_enable_started", ("adapters", targets.Count));

                if (!await EnableAllAsync(targets).ConfigureAwait(false))
                {
                    SetState(ToggleState.Faulted);
                    return new ToggleResult(ToggleState.Faulted, ToggleOutcome.PartialFailure, "force enable incomplete");
                }
            }

            // A target the journal records but the classifier no longer includes
            // was not among the adapters enabled above. Verify the record as
            // well before dropping it, so a journal entry for an adapter that is
            // still disabled is not cleared on the strength of other adapters.
            var recorded = ReadRecordedTargets();

            if (recorded.Count > 0 && !await AllEnabledAsync(recorded).ConfigureAwait(false))
            {
                _log.LogWarning("toggle.force_enable_recorded_still_disabled", ("adapters", recorded.Count));
                SetState(ToggleState.Faulted);
                return new ToggleResult(ToggleState.Faulted, ToggleOutcome.PartialFailure, "recorded adapter still disabled");
            }

            _journal.Clear();

            if (targets.Count == 0)
            {
                SetState(ToggleState.Connected);
                return new ToggleResult(ToggleState.Connected, ToggleOutcome.NothingToDo, "no disabled physical adapter");
            }

            _log.LogInfo("toggle.force_enabled", ("adapters", targets.Count));
            SetState(ToggleState.Connected);
            return new ToggleResult(ToggleState.Connected, ToggleOutcome.Completed, "forced");
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<SwitchTarget> ReadRecordedTargets()
    {
        var read = _journal.Read();

        return read.Status == JournalStatus.Loaded && read.Document is not null
            ? TargetsFromJournal(read.Document)
            : new List<SwitchTarget>();
    }

    /// <summary>Disconnects when connected and reconnects otherwise.</summary>
    public Task<ToggleResult> ToggleAsync(CancellationToken cancellationToken = default)
    {
        var state = State;

        return state is ToggleState.Disconnected or ToggleState.Faulted
            ? ReconnectAsync(cancellationToken)
            : DisconnectAsync(cancellationToken);
    }

    /// <summary>
    /// Startup reconciliation: if a journal from an earlier run exists, the tool
    /// took the machine offline and did not finish restoring it, so the adapters
    /// it disabled are enabled now and the journal is cleared.
    /// </summary>
    /// <remarks>
    /// A missing journal means there is nothing to restore and nothing is
    /// touched. This is deliberate: enabling adapters on every start would undo
    /// a deliberate disable the user made outside this tool.
    /// </remarks>
    public async Task<ToggleResult> RecoverOnStartupAsync(CancellationToken cancellationToken = default)
    {
        if (!TryEnter())
        {
            return new ToggleResult(State, ToggleOutcome.Busy, null);
        }

        try
        {
            var read = _journal.Read();

            if (read.Status != JournalStatus.Loaded || read.Document is null)
            {
                SetState(ToggleState.Connected);
                return new ToggleResult(ToggleState.Connected, ToggleOutcome.NothingToDo, read.Status.ToString());
            }

            var targets = TargetsFromJournal(read.Document);

            if (targets.Count == 0)
            {
                _journal.Clear();
                SetState(ToggleState.Connected);
                return new ToggleResult(ToggleState.Connected, ToggleOutcome.NothingToDo, "empty journal");
            }

            SetState(ToggleState.Reconnecting);
            _log.LogWarning("toggle.recovering_on_start", ("adapters", targets.Count));

            if (!await EnableAllAsync(targets).ConfigureAwait(false))
            {
                SetState(ToggleState.Faulted);
                return new ToggleResult(ToggleState.Faulted, ToggleOutcome.PartialFailure, "recovery incomplete");
            }

            _journal.Clear();
            _log.LogInfo("toggle.recovered_on_start", ("adapters", targets.Count));
            SetState(ToggleState.Connected);
            return new ToggleResult(ToggleState.Connected, ToggleOutcome.Completed, "recovered");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Reconciles the state against an observation of the adapters. It never
    /// changes an adapter: when every adapter the journal records is enabled
    /// again, or gone, the record no longer describes the machine, so it is
    /// dropped and the state returns to connected.
    /// </summary>
    /// <remarks>
    /// The user can enable an adapter from Device Manager while the tool runs,
    /// and a USB adapter can be unplugged. Without this the tray would keep
    /// claiming a disconnect that no longer exists until the next start. A
    /// journal that cannot be read, or one that still matches the device state,
    /// leaves the state alone. <see cref="ToggleState.Faulted"/> in particular
    /// is not cleared here: it means the last operation did not finish cleanly,
    /// and only an explicit request or the next start may claim otherwise.
    /// </remarks>
    public ToggleResult Observe(IReadOnlyList<AdapterSnapshot> snapshots)
    {
        ArgumentNullException.ThrowIfNull(snapshots);

        if (!_gate.Wait(0))
        {
            return new ToggleResult(State, ToggleOutcome.Busy, null);
        }

        try
        {
            var current = State;

            if (current is ToggleState.Disconnecting or ToggleState.Reconnecting or ToggleState.Faulted)
            {
                return new ToggleResult(current, ToggleOutcome.NothingToDo, null);
            }

            var read = _journal.Read();

            if (read.Status != JournalStatus.Loaded || read.Document is null)
            {
                return new ToggleResult(current, ToggleOutcome.NothingToDo, read.Status.ToString());
            }

            var targets = TargetsFromJournal(read.Document);

            if (targets.Count == 0)
            {
                _journal.Clear();
                SetState(ToggleState.Connected);
                return new ToggleResult(ToggleState.Connected, ToggleOutcome.NothingToDo, "empty journal");
            }

            var stillDisabled = CountDisabled(snapshots, targets);

            if (stillDisabled > 0)
            {
                if (current != ToggleState.Disconnected)
                {
                    _log.LogInfo("toggle.observed_disconnected", ("adapters", stillDisabled));
                    SetState(ToggleState.Disconnected);
                }

                return new ToggleResult(State, ToggleOutcome.NothingToDo, null);
            }

            // Every adapter the journal names is enabled again or gone. Keeping
            // the record would make the next start enable adapters that are
            // already on, and the tray would keep offering a reconnect for a
            // disconnect that no longer exists.
            _journal.Clear();
            _log.LogInfo("toggle.observed_restored", ("adapters", targets.Count));
            SetState(ToggleState.Connected);
            return new ToggleResult(ToggleState.Connected, ToggleOutcome.NothingToDo, "restored outside the tool");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static int CountDisabled(IReadOnlyList<AdapterSnapshot> snapshots, List<SwitchTarget> targets)
    {
        var disabled = 0;

        foreach (var target in targets)
        {
            var snapshot = Find(snapshots, target);

            if (snapshot is not null && !snapshot.IsEnabled)
            {
                disabled++;
            }
        }

        return disabled;
    }

    private static List<SwitchTarget> SelectTargets(IReadOnlyList<AdapterSnapshot> snapshots)
    {
        var targets = new List<SwitchTarget>();

        foreach (var snapshot in snapshots)
        {
            if (snapshot.Classification.Include && snapshot.IsEnabled)
            {
                targets.Add(SwitchTarget.From(snapshot));
            }
        }

        return targets;
    }

    private static List<SwitchTarget> TargetsFromJournal(StateDocument document)
    {
        var targets = new List<SwitchTarget>(document.Entries.Count);

        foreach (var entry in document.Entries)
        {
            if (entry.WasEnabled)
            {
                targets.Add(new SwitchTarget(entry.InterfaceId, entry.ConnectionName, entry.PnpDeviceId));
            }
        }

        return targets;
    }

    private bool TryWriteJournal(List<SwitchTarget> targets)
    {
        var entries = new List<JournalEntry>(targets.Count);

        foreach (var target in targets)
        {
            entries.Add(new JournalEntry(target.PnpDeviceId, target.InterfaceId, target.ConnectionName, WasEnabled: true));
        }

        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        try
        {
            _journal.Write(StateDocument.CreateDisconnected(timestamp, entries));
            return true;
        }
        catch (IOException exception)
        {
            _log.LogError("toggle.journal_write_failed", exception);
            return false;
        }
        catch (UnauthorizedAccessException exception)
        {
            _log.LogError("toggle.journal_write_failed", exception);
            return false;
        }
    }

    private async Task<bool> EnableAllAsync(List<SwitchTarget> targets)
    {
        var allSucceeded = true;

        foreach (var target in targets)
        {
            SwitchResult result;

            try
            {
                // No cancellation token: stopping halfway through a restore is
                // the failure this loop exists to avoid.
                result = await _switcher.SetEnabledAsync(target, enabled: true, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _log.LogError("toggle.enable_failed", exception, ("name", target.ConnectionName));
                result = new SwitchResult(SwitchOutcome.CommandFailed, null, exception.GetType().Name);
            }

            if (result.Outcome == SwitchOutcome.AdapterNotFound)
            {
                // The device is gone rather than disabled: a USB adapter that was
                // unplugged, or one removed while the journal survived. Enabling
                // it is impossible, and keeping the journal for it would pin the
                // next start at Faulted forever.
                _log.LogWarning("toggle.enable_missing", ("name", target.ConnectionName));
                continue;
            }

            if (!result.Succeeded)
            {
                allSucceeded = false;
                _log.LogWarning(
                    "toggle.enable_rejected",
                    ("name", target.ConnectionName),
                    ("outcome", result.Outcome.ToString()),
                    ("detail", result.Detail));
            }
        }

        return allSucceeded;
    }

    private async Task<bool> RollbackAsync(List<SwitchTarget> targets)
    {
        if (targets.Count == 0)
        {
            return true;
        }

        _log.LogWarning("toggle.rollback_started", ("adapters", targets.Count));
        var restored = await EnableAllAsync(targets).ConfigureAwait(false);

        if (restored)
        {
            _log.LogInfo("toggle.rollback_completed", ("adapters", targets.Count));
        }
        else
        {
            _log.LogError("toggle.rollback_incomplete", null, ("adapters", targets.Count));
        }

        return restored;
    }

    /// <summary>
    /// Reads the adapters back and reports whether every target is enabled. A
    /// target that is no longer present counts as restored, for the same reason
    /// <see cref="EnableAllAsync"/> does not fail on it.
    /// </summary>
    /// <remarks>
    /// This runs without the caller's cancellation token: it answers "is the
    /// machine back online", and a cancelled answer would be read as "no".
    /// </remarks>
    private async Task<bool> AllEnabledAsync(List<SwitchTarget> targets)
    {
        IReadOnlyList<AdapterSnapshot> snapshots;

        try
        {
            snapshots = await _catalog.EnumerateAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Not being able to read the state is not the same as the state being
            // restored, so the caller must keep the journal.
            _log.LogError("toggle.verify_failed", exception);
            return false;
        }

        return CountDisabled(snapshots, targets) == 0;
    }

    private static AdapterSnapshot? Find(IReadOnlyList<AdapterSnapshot> snapshots, SwitchTarget target)
    {
        AdapterSnapshot? byInterfaceId = null;

        foreach (var snapshot in snapshots)
        {
            var facts = snapshot.Facts;

            if (!string.IsNullOrWhiteSpace(target.PnpDeviceId)
                && !string.IsNullOrWhiteSpace(facts.PnpDeviceId)
                && string.Equals(facts.PnpDeviceId, target.PnpDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return snapshot;
            }

            if (byInterfaceId is null
                && string.Equals(
                    NormalizeId(facts.InterfaceId),
                    NormalizeId(target.InterfaceId),
                    StringComparison.OrdinalIgnoreCase))
            {
                byInterfaceId = snapshot;
            }
        }

        return byInterfaceId;
    }

    private static string NormalizeId(string value) => value.Trim().Trim('{', '}');

    private bool RemoteSessionBlocksDisconnect() =>
        !_allowRemoteSession && _sessionProbe?.IsRemoteSession == true;

    private bool TryEnter()
    {
        if (!_gate.Wait(0))
        {
            _log.LogInfo("toggle.busy");
            return false;
        }

        return true;
    }

    private void SetState(ToggleState state)
    {
        lock (_stateLock)
        {
            _state = state;
        }
    }
}
