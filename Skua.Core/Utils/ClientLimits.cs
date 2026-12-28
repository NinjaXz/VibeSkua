using Skua.Core.Interfaces;

namespace Skua.Core.Utils;

/// <summary>
/// What a client behind another tab, or in headless mode, is limited to (frame rate, quality, sound), and giving the
/// account's own settings back when the limit ends.
/// </summary>
/// <remarks>
/// A Flash write that fails says nothing, so every setting given back is read again: it is forgotten only once the
/// game shows it, and the next <see cref="Update"/> (the window calls it every second) tries again until then. The
/// volume is the exception: it is given up after a few tries.
/// </remarks>
public sealed class ClientLimits(IFlashUtil flash)
{
    public const int LimitedFps = 2;
    // The game's SoundFX plays every sound through its own SoundTransform, the field "stf". Read from the game's root,
    // not through "world": a logout clears the world but keeps the mixer, and its volume, for the next login.
    private const string MixerVolumePath = "mixer.stf.volume";
    // A volume that can't be read (nothing loaded yet) is tried again only this often, in updates (seconds).
    private const int UnreadableVolumePause = 10;
    // A volume the game does not take back is given up after this many updates.
    private const int MaxVolumeRestores = 5;

    // What the game was set to before it was limited; null when it was not changed, or was given back.
    private int? _ownFps;
    private string? _ownQuality;
    private double? _ownVolume;
    private int _volumePause;
    private int _volumeRestores;

    /// <summary>Whether a setting is still waiting to be given back.</summary>
    public bool HasSavedSettings => _ownFps is not null || _ownQuality is not null || _ownVolume is not null;

    /// <summary>
    /// Applies or lifts the limits. Also called every second while limited: the game goes back to its own frame rate,
    /// quality and volume on a login and when its settings change, and that newer setting is the one given back later.
    /// </summary>
    /// <param name="limitGraphics">A hidden tab or headless mode.</param>
    /// <param name="mute">Headless mode.</param>
    public void Update(bool limitGraphics, bool mute)
    {
        Try(limitGraphics ? LimitGraphics : RestoreGraphics);
        Try(mute ? Mute : RestoreVolume);
    }

    private static void Try(Action action)
    {
        try { action(); }
        catch { }
    }

    private void LimitGraphics()
    {
        int fps = flash.GetGameObject<int>("stage.frameRate");
        if (fps > LimitedFps)
        {
            _ownFps = fps;
            flash.SetGameObject("stage.frameRate", LimitedFps);
        }

        if (flash.GetGameObject<string>("stage.quality") is { Length: > 0 } quality
            && !quality.Equals("LOW", StringComparison.OrdinalIgnoreCase))
        {
            _ownQuality = quality;
            flash.SetGameObject("stage.quality", "LOW");
        }
    }

    private void RestoreGraphics()
    {
        // Each one on its own: a failed frame rate must not keep the quality from being given back.
        Try(() =>
        {
            if (_ownFps is not { } fps)
                return;
            flash.SetGameObject("stage.frameRate", fps);
            if (flash.GetGameObject<int>("stage.frameRate") == fps)
                _ownFps = null;
        });
        Try(() =>
        {
            if (_ownQuality is not { } quality)
                return;
            flash.SetGameObject("stage.quality", quality);
            if (string.Equals(flash.GetGameObject<string>("stage.quality"), quality, StringComparison.OrdinalIgnoreCase))
                _ownQuality = null;
        });
    }

    private void Mute()
    {
        _volumeRestores = 0;
        if (_volumePause > 0)
        {
            _volumePause--;
            return;
        }

        // Nothing is saved or written when the volume can't be read: each failed Flash call costs time on the UI thread.
        if (flash.GetGameObject<double?>(MixerVolumePath) is not { } volume)
        {
            _volumePause = UnreadableVolumePause - 1;
            return;
        }
        if (volume <= 0)
            return;
        _ownVolume = volume;
        flash.SetGameObject(MixerVolumePath, 0);
    }

    private void RestoreVolume()
    {
        _volumePause = 0;
        if (_ownVolume is not { } volume)
            return;
        // Counted first: a write that throws is a try too.
        bool lastTry = ++_volumeRestores >= MaxVolumeRestores;
        if (lastTry)
            _ownVolume = null;
        flash.SetGameObject(MixerVolumePath, volume);
        if (!lastTry && flash.GetGameObject<double?>(MixerVolumePath) is { } now && Math.Abs(now - volume) < 0.001)
            _ownVolume = null;
    }
}
