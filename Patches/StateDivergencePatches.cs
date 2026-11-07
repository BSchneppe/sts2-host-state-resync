using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SlayTheDivergence.Resync;
using SlayTheDivergence.Telemetry;
using SlayTheDivergence.Ui;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Checksums;
using MegaCrit.Sts2.Core.Runs;

namespace SlayTheDivergence.Patches;

/// <summary>
/// Vanilla flow on a checksum mismatch:
/// <list type="number">
/// <item>host: <c>ChecksumTracker.CompareChecksums</c> sees the mismatch and sends the client a
/// <see cref="StateDivergenceMessage"/> carrying the host's full <see cref="NetFullCombatState"/> at that checksum;</item>
/// <item>client: <c>OnReceivedStateDivergenceMessage</c> logs both states, echoes its own state back to the host and
/// fires <c>StateDiverged</c> (which on the client only writes a replay);</item>
/// <item>host: <c>OnReceivedStateDivergenceMessage</c> logs both states, fires <c>StateDiverged</c> (error popup) and
/// calls <c>DisconnectClient(sender, NetError.StateDivergence)</c>, which is what throws the client back to the menu.</item>
/// </list>
/// This patch replaces step 2 and 3's tail: the client applies the host's snapshot to its own live state
/// (<see cref="HostStateApplier"/>) and the host keeps the client connected unless it keeps diverging.
/// Logging, the echo and RitsuLib's diagnostics hooks on <c>LogStateDivergence</c> are untouched, because the original
/// private method is still invoked. (Its Sentry report does not go out: the game turns Sentry off when it runs modded.)
/// </summary>
[HarmonyPatch(typeof(ChecksumTracker), "OnReceivedStateDivergenceMessage")]
public static class OnReceivedStateDivergenceMessagePatch
{
    private static readonly FieldInfo? NetServiceField = AccessTools.Field(typeof(ChecksumTracker), "_netService");
    private static readonly FieldInfo? ChecksumsField = AccessTools.Field(typeof(ChecksumTracker), "_checksums");
    private static readonly MethodInfo? LogStateDivergenceMethod = AccessTools.Method(typeof(ChecksumTracker), "LogStateDivergence");
    private static readonly Type? TrackedChecksumType = AccessTools.Inner(typeof(ChecksumTracker), "TrackedChecksum");
    private static readonly FieldInfo? TrackedDataField = TrackedChecksumType != null ? AccessTools.Field(TrackedChecksumType, "data") : null;
    private static readonly FieldInfo? TrackedFullStateField = TrackedChecksumType != null ? AccessTools.Field(TrackedChecksumType, "fullState") : null;

    private static bool ReflectionOk =>
        NetServiceField != null && ChecksumsField != null && LogStateDivergenceMethod != null &&
        TrackedDataField != null && TrackedFullStateField != null;

    /// <summary>
    /// Set while the host has decided to fall back to the vanilla kick, so <see cref="RunManagerStateDivergedPatch"/>
    /// lets the vanilla error popup through.
    /// </summary>
    public static bool VanillaHandlingInProgress { get; private set; }

    /// <summary>Host: what the client's copy of the checkpoint has different from ours, for the notice. Never throws.</summary>
    private static List<(string What, string Detail)>? DriftOf(object? local, StateDivergenceMessage message)
    {
        try
        {
            return local != null && TrackedFullStateField!.GetValue(local) is NetFullCombatState ours
                ? StateDiff.Describe(ours, message.senderCombatState)
                : null;
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"Could not describe the client's drift: {e.Message}");
            return null;
        }
    }

    public static bool Prefix(ChecksumTracker __instance, StateDivergenceMessage message, ulong senderId)
    {
        if (!ReflectionOk)
        {
            MainFile.Logger.Warn("ChecksumTracker internals changed; falling back to vanilla divergence handling");
            return true;
        }

        var netService = NetServiceField!.GetValue(__instance) as INetGameService;
        if (netService == null || netService.Type == NetGameType.Replay || netService.Type == NetGameType.Singleplayer)
        {
            return true;
        }

        // Everything before the first strike or the vanilla logging is read-only. After that, handing over to
        // vanilla would run those side effects a second time (another echo, another strike, a kick on the host).
        bool committed = false;
        try
        {
            uint id = message.senderChecksum.id;
            var checksums = (IList)ChecksumsField!.GetValue(__instance)!;
            int index = -1;
            object? local = null;
            for (int i = 0; i < checksums.Count; i++)
            {
                var data = (NetChecksumData)TrackedDataField!.GetValue(checksums[i])!;
                if (data.id == id)
                {
                    index = i;
                    local = checksums[i];
                    break;
                }
            }

            // A resync already applied makes every checkpoint taken before it stale: their snapshots still carry the
            // drift, so merging them would subtract it a second time, and each echo would cost the client a strike.
            if (netService.Type == NetGameType.Client && !ResyncFence.TryHandle(__instance, id))
            {
                MainFile.Logger.Info($"Ignoring divergence #{id}: it is duplicated, out of order, or predates the resync applied before checksum #{ResyncFence.Of(__instance)}");
                return false;
            }

            bool kick = false;
            int strikes = 0;
            if (netService.Type == NetGameType.Host && !DivergenceStrikes.TryRecord(senderId, id, out strikes))
            {
                MainFile.Logger.Info($"Ignoring old or duplicate divergence echo #{id} from {senderId}");
                return false;
            }
            committed = true;
            if (netService.Type == NetGameType.Host)
            {
                kick = strikes > Settings.MaxConsecutiveStrikes;
                MainFile.Logger.Warn(kick
                    ? $"Client {senderId} diverged {strikes} times in a row without a matching checksum; giving up and disconnecting it (vanilla behaviour)"
                    : $"Client {senderId} diverged at checksum {id} (strike {strikes}/{Settings.MaxConsecutiveStrikes}); keeping it connected, it will resync from our state");
            }

            long diagnosticsStarted = Stopwatch.GetTimestamp();
            double diagnosticsMilliseconds;
            VanillaHandlingInProgress = kick;
            try
            {
                if (index < 0)
                {
                    MegaCrit.Sts2.Core.Logging.Log.Error(
                        $"Received state divergence message for checksum ID {id} that has fallen out of our list! (Our next ID: {__instance.NextId})");
                }
                else
                {
                    // Vanilla logging, echo to host, StateDiverged event. RitsuLib hooks here too.
                    LogStateDivergenceMethod!.Invoke(__instance, new[] { local!, message, senderId, index });
                }
            }
            catch (Exception e)
            {
                // Another mod's prefix or a StateDiverged subscriber threw; the echo may already have cost the client
                // its strike. Carry on with our own handling rather than leave the divergence unrepaired.
                MainFile.Logger.Warn($"Vanilla divergence logging failed, continuing: {(e as TargetInvocationException)?.InnerException ?? e}");
            }
            finally
            {
                VanillaHandlingInProgress = false;
                diagnosticsMilliseconds = Stopwatch.GetElapsedTime(diagnosticsStarted).TotalMilliseconds;
            }

            if (netService.Type == NetGameType.Host)
            {
                ResyncTelemetry.HostDivergence(senderId, id, strikes, kick, diagnosticsMilliseconds);
                if (kick)
                {
                    (netService as NetHostGameService)?.DisconnectClient(senderId, NetError.StateDivergence);
                    DivergenceStrikes.Forget(senderId);
                    ResyncNotices.Kicked(senderId, strikes, netService);
                }
                else
                {
                    ResyncNotices.Repairing(senderId, strikes, netService, DriftOf(local, message));
                }
                return false;
            }

            // Client: heal ourselves from the host's snapshot.
            var baseState = index >= 0 ? TrackedFullStateField!.GetValue(local) as NetFullCombatState : null;
            if (baseState == null)
            {
                // Without our own snapshot of that checkpoint there is nothing to merge against: the host values are
                // 20+ checkpoints old by now. The next divergence still in our history repairs it properly.
                MainFile.Logger.Warn($"No local snapshot for checksum #{id} any more; skipping this resync");
                return false;
            }
            var runState = RunManager.Instance.DebugOnlyGetState();
            if (runState == null)
            {
                MainFile.Logger.Warn("No run state to resync into");
                return false;
            }

            long applyStarted = Stopwatch.GetTimestamp();
            var result = HostStateApplier.Apply(runState, message.senderCombatState, baseState, id,
                CardIdLayouts.TakeFromHost(id), CardIdLayouts.GetLocal(id), checkpointAdvanced: __instance.NextId > id + 1);
            double applyMilliseconds = Stopwatch.GetElapsedTime(applyStarted).TotalMilliseconds;
            if (result.FixedCount > 0)
            {
                ResyncFence.Set(__instance, __instance.NextId);
            }
#if DEBUG
            Testing.DivergenceConsoleCmd.LastResult = result;
#endif
            MainFile.Logger.Info(result.ToLogString());
            ResyncTelemetry.RepairAttempt(id, __instance.NextId, result, applyMilliseconds, diagnosticsMilliseconds);
            ResyncNotices.Resynced(result, netService);
            return false;
        }
        catch (Exception e)
        {
            if (committed)
            {
                MainFile.Logger.Error($"Resync handling failed after the divergence was already handled: {e}");
                return false;
            }
            MainFile.Logger.Warn($"Resync handling failed, falling back to vanilla: {e}");
            return true;
        }
    }
}

/// <summary>
/// Host side: a matching checksum from a client means that client is in sync again, so its strike counter resets.
/// <c>CompareChecksums(TrackedChecksum localChecksum, NetChecksumData remoteChecksum, ulong remoteId)</c>;
/// the first parameter is a private nested struct, hence <c>object</c>.
/// </summary>
[HarmonyPatch(typeof(ChecksumTracker), "CompareChecksums")]
public static class CompareChecksumsPatch
{
    private static readonly Type? TrackedChecksumType = AccessTools.Inner(typeof(ChecksumTracker), "TrackedChecksum");
    private static readonly FieldInfo? TrackedDataField = TrackedChecksumType != null ? AccessTools.Field(TrackedChecksumType, "data") : null;
    private static readonly FieldInfo? NetServiceField = AccessTools.Field(typeof(ChecksumTracker), "_netService");

    /// <summary>
    /// On a mismatch, send the client our card IDs at that checksum before vanilla sends the
    /// <see cref="StateDivergenceMessage"/>; same reliable channel, so they arrive in that order.
    /// </summary>
    public static void Prefix(ChecksumTracker __instance, object localChecksum, NetChecksumData remoteChecksum, ulong remoteId)
    {
        try
        {
            if (TrackedDataField == null || NetServiceField?.GetValue(__instance) is not INetGameService netService ||
                netService.Type != NetGameType.Host)
            {
                return;
            }
            var local = (NetChecksumData)TrackedDataField.GetValue(localChecksum)!;
            if (local.id != remoteChecksum.id || local.checksum == remoteChecksum.checksum)
            {
                return;
            }
            var layout = CardIdLayouts.GetLocal(local.id);
            if (layout == null)
            {
                MainFile.Logger.Warn($"No card ID layout recorded for checksum #{local.id}; client {remoteId} will rebuild piles by value");
                return;
            }
            netService.SendMessage(new DivergenceCardIdLayoutMessage { checksumId = local.id, layout = layout.Value }, remoteId);
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"Could not send card ID layout: {e.Message}");
        }
    }

    public static void Postfix(ChecksumTracker __instance, object localChecksum, NetChecksumData remoteChecksum, ulong remoteId)
    {
        if (TrackedDataField == null)
        {
            return;
        }
        try
        {
            var local = (NetChecksumData)TrackedDataField.GetValue(localChecksum)!;
            if (local.id == remoteChecksum.id && local.checksum == remoteChecksum.checksum && DivergenceStrikes.Reset(remoteId, remoteChecksum.id))
            {
                ResyncTelemetry.HostRecovered(remoteId, remoteChecksum.id);
                ResyncNotices.Recovered(remoteId, NetServiceField?.GetValue(__instance) as INetGameService);
            }
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"Could not process a matching checksum from {remoteId}: {e.Message}");
        }
    }
}

/// <summary>
/// <c>RunManager.StateDiverged</c> is the <c>ChecksumTracker.StateDiverged</c> subscriber. On the host it opens a modal
/// error popup, on the client it logs "abandoning run" and writes a replay. Neither fits a session that continues, so
/// it is skipped unless the host has decided to kick after all. The replay is still written on the client because it
/// is useful for diagnosing what went wrong.
/// </summary>
[HarmonyPatch(typeof(RunManager), "StateDiverged")]
public static class RunManagerStateDivergedPatch
{
    public static bool Prefix(RunManager __instance, ulong divergedFrom, NetFullCombatState state)
    {
        if (OnReceivedStateDivergenceMessagePatch.VanillaHandlingInProgress)
        {
            return true;
        }
        var type = __instance.NetService?.Type;
        if (type == NetGameType.Replay || type == null)
        {
            return true;
        }
        if (type == NetGameType.Client)
        {
            try
            {
                __instance.WriteReplay(stopRecording: false);
            }
            catch (Exception e)
            {
                MainFile.Logger.Warn($"Could not write divergence replay: {e.Message}");
            }
        }
        return false;
    }
}

/// <summary>Per-client divergences, ordered by checkpoint ID so late messages cannot change a newer incident.</summary>
public static class DivergenceStrikes
{
    private static readonly Dictionary<ulong, RecoverySequence> Sequences = new();

    private static RecoverySequence Of(ulong clientId)
    {
        if (!Sequences.TryGetValue(clientId, out var sequence))
        {
            sequence = new RecoverySequence();
            Sequences.Add(clientId, sequence);
        }
        return sequence;
    }

    public static bool TryRecord(ulong clientId, uint checksumId, out int strikes)
    {
        var sequence = Of(clientId);
        bool recorded = sequence.TryDiverge(checksumId);
        strikes = sequence.Strikes;
        return recorded;
    }

    /// <summary>A new run starts every client from zero, including the message-order history.</summary>
    public static void Clear() => Sequences.Clear();

    /// <summary>The client was kicked; if it rejoins, it starts from zero.</summary>
    public static void Forget(ulong clientId) => Sequences.Remove(clientId);

    public static string Describe()
    {
        var active = Sequences.Where(kv => kv.Value.Strikes > 0).Select(kv => $"{kv.Key}: {kv.Value.Strikes}").ToList();
        return active.Count == 0 ? "none" : string.Join(", ", active);
    }

    /// <returns>Whether this match is newer than the divergence and ends its incident.</returns>
    public static bool Reset(ulong clientId, uint checksumId)
    {
        if (!Of(clientId).Match(checksumId)) return false;
        MainFile.Logger.Info($"Client {clientId} produced a newer matching checksum again; divergence strikes reset");
        return true;
    }
}

/// <summary>
/// Client-side duplicate suppression and the first checkpoint ID generated after the last resync that changed state.
/// Kept per tracker because every run gets a new tracker whose IDs start at 0 again.
/// </summary>
public static class ResyncFence
{
    private static readonly ConditionalWeakTable<ChecksumTracker, RepairSequence> Sequences = new();

    public static uint Of(ChecksumTracker tracker) => Sequences.GetValue(tracker, static _ => new RepairSequence()).Fence;

    public static bool TryHandle(ChecksumTracker tracker, uint checksumId) => Sequences.GetValue(tracker, static _ => new RepairSequence()).TryHandle(checksumId);

    public static void Set(ChecksumTracker tracker, uint nextId) => Sequences.GetValue(tracker, static _ => new RepairSequence()).AppliedBefore(nextId);
}
