using Newtonsoft.Json;
using Skua.Core.Interfaces;

namespace ButlerV5;

/// <summary>
/// Casts the equipped class's friendly-target skills while there is nothing to fight.
/// The game marks them itself (<c>tgt == "f"</c>, the tooltip's "friendly targets"), so
/// no per-class list is needed. Without a target the game aims them at the caster and
/// adds the other players in the cell, up to the skill's target limit.
/// </summary>
public class FriendlyBuffs
{
    private const int RefusedRetryMs = 5000;

    private readonly IScriptInterface _bot;
    private readonly Dictionary<string, DateTime> _retryAt = new();

    public FriendlyBuffs(IScriptInterface bot)
    {
        _bot = bot;
    }

    /// <summary>
    /// Casts at most one ready friendly skill (they share the global cooldown), the one
    /// used longest ago first so a short cooldown can't starve the others.
    /// </summary>
    public void CastNext()
    {
        List<GameAction?>? actions = _bot.Flash.GetGameObject<List<GameAction?>>("world.actions.active");
        if (actions is null)
            return;

        // Slots 0-4 are the class; 5 is the potion.
        List<(int Slot, GameAction Skill)> buffs = actions
            .Take(5)
            .Select((skill, slot) => (slot, skill))
            .Where(s => s.skill is { Target: "f", IsOk: true } && s.skill.Auto != true)
            .Select(s => (s.slot, s.skill!))
            .OrderBy(s => s.Item2.LastUse ?? 0)
            .ToList();
        if (buffs.Count == 0)
            return;

        int mana = _bot.Player.Mana;
        double manaCost = _bot.Flash.GetGameObject<double>("world.myAvatar.dataLeaf.sta.$cmc", 1);
        DateTime now = DateTime.UtcNow;

        foreach ((int slot, GameAction skill) in buffs)
        {
            // Checked here because the game answers a too-early press with a chat warning.
            if (Math.Round((skill.Mana ?? 0) * manaCost) > mana)
                continue;
            if (_retryAt.TryGetValue(skill.Name, out DateTime retryAt) && now < retryAt)
                continue;
            if (!_bot.Skills.UseSkill(slot)) // still on cooldown
                continue;

            // The cast can leave us targeting ourselves, which would block real targeting.
            _bot.Combat.UntargetSelf();

            // UseSkill reports the press, not the cast. An unchanged timestamp means the
            // game refused it (stunned, needs a battle pet...): don't press it every tick.
            double lastUse = _bot.Flash.GetGameObject<double>($"world.actions.active[{slot}].ts");
            if (lastUse == (skill.LastUse ?? 0))
            {
                _retryAt[skill.Name] = now.AddMilliseconds(RefusedRetryMs);
                DebugLog.Log("Follower", $"buff {slot} '{skill.Name}' refused by the game - retrying in 5s");
                continue;
            }

            DebugLog.Log("Follower", $"buffing with {slot} '{skill.Name}' (no enemy)");
            return;
        }
    }

    /// <summary>The fields of a game skill that matter here.</summary>
    private sealed class GameAction
    {
        [JsonProperty("nam")]
        public string Name { get; set; } = "";

        /// <summary>h = hostile, f = friendly, s = self.</summary>
        [JsonProperty("tgt")]
        public string? Target { get; set; }

        [JsonProperty("auto")]
        public bool? Auto { get; set; }

        /// <summary>False while the class rank hasn't unlocked the skill.</summary>
        [JsonProperty("isOK")]
        public bool? IsOk { get; set; }

        [JsonProperty("mp")]
        public double? Mana { get; set; }

        [JsonProperty("ts")]
        public double? LastUse { get; set; }
    }
}
