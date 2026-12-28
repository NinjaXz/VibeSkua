namespace ButlerV5;

/// <summary>
/// Reads the room number from the game's own area name (world.strAreaName), e.g.
/// "yulgar-9123". The room title in the game UI shows the same name, but Streamer Mode
/// overwrites it with the bare map name.
/// </summary>
public static class RoomName
{
    /// <returns>The room number, or "" when the area name has none (or couldn't be read).</returns>
    public static string NumberOf(string? areaName)
    {
        // Party areas read "map-room:party".
        string name = (areaName ?? "").Trim('"', ' ').Split(':')[0];
        int dash = name.LastIndexOf('-');
        if (dash <= 0 || dash == name.Length - 1)
            return "";

        string room = name[(dash + 1)..];
        return room.All(char.IsAsciiDigit) ? room : "";
    }
}
