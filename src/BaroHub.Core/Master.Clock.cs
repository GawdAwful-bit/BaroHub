namespace BaroHub;

public sealed partial class Master
{
    public void ReloadHubSettings(string path) => ApplyHubSettings(HubSettings.Read(path));

    public void ApplyHubSettings(HubSettings settings)
    {
        lock (gate)
        {
            var interval = settings.ShiftSeconds is int seconds ? TimeSpan.FromSeconds(seconds) : state.ShiftInterval;
            if (state.RunWhileEmpty == settings.RunWhileEmpty && state.PvpEnabled == settings.PvpEnabled &&
                state.Permadeath == settings.Permadeath && state.ShiftInterval == interval) { return; }
            var now = clock.GetUtcNow();
            // Keep overdue deadlines on their old cadence until the clock has caught up.
            if (state.ShiftInterval != interval && state.PausedShiftRemaining is null && state.NextShiftAt <= now) { return; }
            Change(draft =>
            {
                if (draft.ShiftInterval != interval)
                {
                    var remaining = draft.PausedShiftRemaining ?? draft.NextShiftAt - now;
                    if (remaining > TimeSpan.Zero)
                    {
                        remaining = TimeSpan.FromTicks((long)Math.Round(remaining.Ticks * (interval / draft.ShiftInterval)));
                    }
                    if (draft.PausedShiftRemaining.HasValue) { draft.PausedShiftRemaining = remaining; }
                    else { draft.NextShiftAt = now + remaining; }
                    draft.ShiftInterval = interval;
                }
                draft.RunWhileEmpty = settings.RunWhileEmpty;
                draft.PvpEnabled = settings.PvpEnabled;
                draft.Permadeath = settings.Permadeath;
                return settings;
            });
        }
    }

    public void SetRunWhileEmpty(bool enabled)
    {
        lock (gate)
        {
            if (state.RunWhileEmpty != enabled) { Change(draft => draft.RunWhileEmpty = enabled); }
        }
    }

    // Workers report only players attached to the loaded level. A lobby connection does not count.
    public Player SetPlayerLoaded(string playerId, Guid workerId, bool loaded) => Change(draft =>
    {
        var player = draft.Players[playerId];
        Need(player.WorkerId == workerId && draft.Workers[workerId].Status == WorkerStatus.Ready,
            "Worker does not own the player's loaded presence.");
        return draft.Players[playerId] = player with { IsLoaded = loaded };
    });

    public void ReportLoadedPlayers(Guid workerId, IReadOnlyCollection<string> loadedPlayers) => Change(draft =>
    {
        Need(draft.Workers[workerId].Status == WorkerStatus.Ready, "Worker is not ready to report loaded players.");
        var confirmed = loadedPlayers.ToHashSet(StringComparer.Ordinal);
        Need(confirmed.All(id => draft.Players.TryGetValue(id, out var player) && player.WorkerId == workerId),
            "The worker reported a player it does not own.");
        foreach (var player in draft.Players.Values.Where(player => player.WorkerId == workerId).ToArray())
        {
            draft.Players[player.Id] = player with { IsLoaded = confirmed.Contains(player.Id) };
        }
        return true;
    });

    public void ReportWorkerExited(Guid workerId) => Change(draft =>
    {
        ReleaseNpcEncounters(draft, workerId);
        var worker = draft.Workers[workerId];
        draft.RoundMoves.Remove(workerId);
        foreach (var player in draft.Players.Values.Where(player => player.WorkerId == workerId && player.IsLoaded).ToArray())
        {
            draft.Players[player.Id] = player with { IsLoaded = false };
        }
        foreach (var swap in draft.SubmarineSwaps.Values.Where(swap => swap.WorkerId == workerId &&
            swap.Status is SubmarineSwapStatus.AwaitingApproval or SubmarineSwapStatus.Approved).ToArray())
        {
            draft.SubmarineSwaps[swap.Id] = swap with { Status = SubmarineSwapStatus.Cancelled };
        }
        return draft.Workers[workerId] = worker with { Status = WorkerStatus.Stopped };
    });

    public int AdvanceDueShifts(int batchLimit = 100)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchLimit);
        lock (gate)
        {
            if (state.PausedShiftRemaining.HasValue) { return 0; }
            var now = clock.GetUtcNow();
            int applied = 0;
            while (state.NextShiftAt <= now && applied < batchLimit)
            {
                Change(draft =>
                {
                    draft.Shift++;
                    simulation.Advance(draft);
                    RecoverFactionReputation(draft);
                    draft.WorldRevision++;
                    draft.NextShiftAt += draft.ShiftInterval;
                    return draft.Shift;
                });
                applied++;
            }
            if (applied == 0 && !state.RunWhileEmpty && state.ClockObservedAt != now)
            {
                // After a crash, resume from the last durable observation of online time.
                Change(draft => draft.ClockObservedAt = now);
            }
            return applied;
        }
    }

    public async Task RunClockAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        do
        {
            while (!stopping.IsCancellationRequested && AdvanceDueShifts() == 100)
            {
                await Task.Yield();
            }
        } while (await timer.WaitForNextTickAsync(stopping));
    }

    private static void UpdateClockState(Campaign draft, DateTimeOffset now)
    {
        bool running = draft.RunWhileEmpty || draft.Players.Values.Any(player => player.IsLoaded);
        if (running)
        {
            if (draft.PausedShiftRemaining is TimeSpan remaining)
            {
                draft.NextShiftAt = now + remaining;
                draft.PausedShiftRemaining = null;
            }
            draft.ClockObservedAt = now;
        }
        else
        {
            draft.PausedShiftRemaining ??= draft.ClockObservedAt is null
                ? draft.ShiftInterval
                : draft.NextShiftAt - now;
            draft.ClockObservedAt = null;
        }
    }

    private static void ResetWorkerPresence(Campaign campaign)
    {
        foreach (var player in campaign.Players.Values.Where(player => player.IsLoaded).ToArray())
        {
            campaign.Players[player.Id] = player with { IsLoaded = false };
        }
        if (campaign.RunWhileEmpty) { return; }
        campaign.PausedShiftRemaining ??= campaign.ClockObservedAt is DateTimeOffset observed
            ? campaign.NextShiftAt - observed
            : campaign.ShiftInterval;
        campaign.ClockObservedAt = null;
    }
}
