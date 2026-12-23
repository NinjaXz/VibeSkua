using Skua.Core.Models;

namespace Skua.Core.Scripts;

// A login spawns the character on a public map (Battleon), where a bot account standing idle while its script
// compiles draws attention. As soon as the character has loaded, send it to its house, or to a private whitemap
// room when it has none. Only the first map after a login counts, and only while the character is still there.
public partial class ScriptInterface
{
    internal static readonly string[] PublicSpawnMaps = { "battleon", "oaklore", "bludrutbrawl" };

    private volatile bool _houseAfterLogin;
    private volatile bool _characterLoaded;

    private void ArmHouseAfterLogin()
    {
        _characterLoaded = false;
        // Off by default: someone who logs in to play does not expect to be moved. Read from the file, because the
        // option may have been changed in another client's window since this one loaded its settings.
        _houseAfterLogin = SettingsFileReader.ReadBool("client", "HouseAfterLogin");
    }

    private void OnCharacterLoadedForHouse() => _characterLoaded = true;

    private void OnMapJoinedForHouse(string? mapName)
    {
        if (!_houseAfterLogin)
            return;
        _houseAfterLogin = false;
        if (!IsPublicSpawnMap(mapName))
            return;

        string spawn = mapName!;
        _ = Task.Run(async () =>
        {
            try
            {
                // The character load (loadInventoryBig, "Character load complete") comes right after the map
                // join: move the moment it arrives. Player.Playing is only a fallback, it turns true seconds later.
                for (int i = 0; i < 300 && !_characterLoaded && !Player.Playing; i++)
                    await Task.Delay(50);
                if (!(_characterLoaded || Player.Playing) || !OnMap(spawn))
                    return;

                // The spawn map's own files must finish loading first: a map change sent while they are still
                // loading can leave the client stuck on "Loading Map Files" for good.
                for (int i = 0; i < 900 && !Map.Loaded; i++)
                    await Task.Delay(50);
                if (!Map.Loaded || !OnMap(spawn))
                    return;

                string user = Player.Username;
                _logger.ScriptLog($"[{DateTime.Now:HH:mm:ss.fff}] [Login] Character loaded on {spawn}: going to the house.");
                Send.Packet($"%xt%zm%house%1%{user}%");
                for (int i = 0; i < 40 && OnMap(spawn); i++)
                    await Task.Delay(250);

                // No house (or the server ignored it): a private whitemap room instead, as CoreBots does.
                if (OnMap(spawn))
                {
                    GoToPrivateRoom(user, "The house did not load");
                    return;
                }

                // Left the spawn map but the new map never finishes loading: a fresh map change restarts the load.
                for (int i = 0; i < 80 && !Map.Loaded; i++)
                    await Task.Delay(250);
                if (!Map.Loaded)
                    GoToPrivateRoom(user, "The house is stuck loading");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine($"[Login] House after login failed: {ex.Message}");
            }
        });
    }

    private void GoToPrivateRoom(string user, string reason)
    {
        int room = Random.Shared.Next(10000, 99999);
        _logger.ScriptLog($"[{DateTime.Now:HH:mm:ss.fff}] [Login] {reason}: going to a private room (whitemap-{room}).");
        Send.Packet($"%xt%zm%cmd%1%tfer%{user}%whitemap-{room}%");
    }

    private bool OnMap(string map) => string.Equals(Map.Name, map, StringComparison.OrdinalIgnoreCase);

    internal static bool IsPublicSpawnMap(string? mapName)
    {
        if (string.IsNullOrWhiteSpace(mapName))
            return false;
        string name = mapName.Split('-')[0];
        return PublicSpawnMaps.Any(m => m.Equals(name, StringComparison.OrdinalIgnoreCase));
    }
}
