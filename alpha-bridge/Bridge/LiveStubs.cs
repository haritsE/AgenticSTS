// Live-game stand-ins for the headless pieces AlphaDefect's encoder references.
// The encoder itself (Observation.cs, Obs/**) is compiled unchanged from
// ~/Games/AlphaDefect/game-v0.114.0/engine/Sts2Headless/Engine.
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Headless;

public sealed record SelectInfo(string? PromptTable, string? PromptKey, string Method, EnchantmentModel? Enchantment,
    AbstractModel? Source = null);

public sealed class PendingCardChoice(IReadOnlyList<CardModel> options, int min, int max, bool cancelable, SelectInfo? info = null)
{
    public SelectInfo? Info { get; } = info;
    public IReadOnlyList<CardModel> Options { get; } = options;
    public int Min { get; } = min;
    public int Max { get; } = max;
    public bool Cancelable { get; } = cancelable;
}

/// <summary>Counts combats won in this game process (the encoder writes it to the frame header).</summary>
public static class UiFlows
{
    public static int CombatsWon { get; set; }
    static bool _wasInCombat;
    /// <summary>Headless NCombatUi.OnCombatWon counts won fights; call once per frame.</summary>
    public static void Track()
    {
        bool now = MegaCrit.Sts2.Core.Combat.CombatManager.Instance.IsInProgress;
        if (_wasInCombat && !now && RunManager.Instance.DebugOnlyGetState()?.Players[0].Creature.IsDead == false) CombatsWon++;
        _wasInCombat = now;
    }
}

/// <summary>
/// The parts of the headless RunSession the encoder reads, backed by the live game.
/// </summary>
public sealed class RunSession
{
    public static RunState State => RunManager.Instance.DebugOnlyGetState()!;

    public int Steps { get; set; }
    public bool CombatOnly { get; set; }
    public PendingCardChoice? Selecting { get; set; }
    public IReadOnlyList<int> SelectedIndices { get; set; } = Array.Empty<int>();
    public bool IsVictory => false;

    internal static (int actual, int nominal, int extra) RestHealInfo(Player p)
    {
        var cr = p.Creature;
        int nominal = (int)HealRestSiteOption.GetHealAmount(p);
        int actual = Math.Clamp(nominal, 0, Math.Max(0, cr.MaxHp - cr.CurrentHp));
        int extra = 0;
        foreach (var m in p.RunState.IterateHookListeners(null))
        {
            int n = m.ModifyExtraRestSiteHealText(p, Array.Empty<MegaCrit.Sts2.Core.Localization.LocString>()).Count;
            if (n > 0 && m.ModifyRestSiteHealAmount(cr, 100m) == 100m) extra += n;
        }
        return (actual, nominal, extra);
    }
}
