using System;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace SlayTheDivergence;

[ModInitializer(nameof(Initialize))]
public partial class MainFile : Node
{
    public const string ModId = "SlayTheDivergence";

    public static MegaCrit.Sts2.Core.Logging.Logger Logger { get; } =
        new(ModId, MegaCrit.Sts2.Core.Logging.LogType.GameSync);

    public static void Initialize()
    {
        var harmony = new Harmony(ModId);
        try
        {
            harmony.PatchAll(typeof(MainFile).Assembly);
            Telemetry.ResyncTelemetry.Initialize();
            Logger.Info($"{ModId} initialized: divergent clients are resynced from the host instead of disconnected " +
                        $"(max {Settings.MaxConsecutiveStrikes} consecutive unhealed divergences before falling back to a kick)");
        }
        catch (Exception e)
        {
            // PatchAll stops at the first target it cannot resolve, leaving the earlier patches applied. A partial
            // set is worse than none (say, the client stays connected but the host still shows the error popup),
            // so take them all back out and leave the game to its vanilla behaviour.
            harmony.UnpatchAll(ModId);
            Logger.Error($"{ModId} failed to patch, so it is disabled and divergences are handled as in vanilla: {e}");
        }
    }
}

public static class Settings
{
    /// <summary>
    /// How many divergence reports the host tolerates from one client without a matching checksum in between.
    /// A resync that works is followed by matching checksums, which resets the counter. A client that keeps
    /// drifting every single checkpoint (something on its side is nondeterministic) is kicked after this many
    /// consecutive divergences, exactly as vanilla would have done on the first one.
    /// </summary>
    public const int MaxConsecutiveStrikes = 6;

    /// <summary>Show the resync notices (toasts and the history pill) on host and client. The log is written either way.</summary>
    public static bool ShowOnScreenText = true;
}
