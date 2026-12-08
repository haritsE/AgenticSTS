// More live-game stand-ins. Out-of-combat screens (rewards, crystal sphere,
// card selection) are not bridged yet, so these report "nothing pending".
using MegaCrit.Sts2.Core.Rewards;

namespace Sts2Headless;

public static class FakeScreens
{
    /// <summary>The live Crystal Sphere minigame while its screen is open (set by LiveDecisions).</summary>
    public static MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame? CrystalSphere { get; set; }
}

public static class AgentCardSelector
{
    public static MegaCrit.Sts2.Core.Models.PotionModel? UsingPotion { get; set; }
}

public static class RewardsFlow
{
    static PendingRewards? _pending;
    public static PendingRewards? Pending => _pending;
    public static void SetPending(PendingRewards? p) => _pending = p;
    /// <summary>While a card reward is open: the rest of its reward screen (as headless RewardsFlow).</summary>
    public static RewardsSet? ActiveSet { get; set; }
    public static Reward? ActiveChoice { get; set; }
    public static IReadOnlySet<Reward>? ActiveAttempted { get; set; }
    // Same rule as AlphaDefect RewardsFlow.Unclaimed: not yet taken, not given up, not the one being looked at.
    public static IEnumerable<Reward> Unclaimed(RewardsSet set, IReadOnlySet<Reward>? attempted, Reward? except) =>
        set.Rewards.Where(r => !r.SuccessfullySelected && !ReferenceEquals(r, except) && (attempted == null || !attempted.Contains(r))
                              && !(r is PotionReward && !set.Player.HasOpenPotionSlots));
}

public static class VirtualFs
{
    // Only used by the catalog exporter, which the bridge never runs.
    public static string ResDir => Path.Combine(Path.GetTempPath(), "alphabridge-res");
}

public sealed class PendingRewards(RewardsSet set, IReadOnlySet<Reward> attempted)
{
    public RewardsSet Set { get; } = set;
    public List<Reward> Available => RewardsFlow.Unclaimed(Set, attempted, null).ToList();
}
