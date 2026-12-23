namespace Skua.Core.Utils;

/// <summary>Rules for the player's values that more than one reader applies.</summary>
public static class PlayerValues
{
    /// <summary>
    /// HP, mana and level as <c>Player.Health</c>, <c>Mana</c> and <c>Level</c> give them: the live value when it is
    /// positive, otherwise the character's own one, never below zero. A live zero (dead) falls back to the character's
    /// value, as those properties always did.
    /// </summary>
    public static int LiveOrCharacter(int live, int character) => live > 0 ? live : Math.Max(0, character);
}
