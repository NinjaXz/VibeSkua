using Skua.Core.Interfaces;

namespace Skua.Core.Utils;

/// <summary>
/// What a client behind another tab, or in headless mode, is limited to (frame rate, quality, sound), and giving the
/// account's own settings back when the limit ends.
/// </summary>
/// <remarks>
/// A Flash write that fails says nothing, so every setting given back is read again: it is forgotten only once the
/// game shows it, and the next <see cref="Update"/> (the window calls it every second) tries again until then.
/// </remarks>
public sealed class ClientLimits(IFlashUtil flash)
{
    public const int LimitedFps = 2;
    private const string MixerVolumePath = "world.rootClass.mixer.soundTransform.volume";

    // What the game was set to before it was limited; null when it was not changed, or was given back.
    private int? _ownFps;
    private string? _ownQuality;
    private double? _ownVolume;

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
        double? volume = flash.GetGameObject<double?>(MixerVolumePath);
        if (volume is null)
            _ownVolume ??= 1; // when the volume can't be read, full volume is given back, as before
        else if (volume > 0)
            _ownVolume = volume;
        else
            return;
        flash.SetGameObject(MixerVolumePath, 0);
    }

    private void RestoreVolume()
    {
        if (_ownVolume is not { } volume)
            return;
        flash.SetGameObject(MixerVolumePath, volume);
        if (flash.GetGameObject<double?>(MixerVolumePath) is { } now && Math.Abs(now - volume) < 0.001)
            _ownVolume = null;
    }
}
