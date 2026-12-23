using System;

namespace Skua.Shared.Avalonia.Utils;

/// <summary>How the app's own windows are drawn. The game draws itself and is not affected.</summary>
public static class UiRendering
{
    /// <summary>
    /// Whether to draw the windows with the graphics card, as before. Off with the "Draw Windows With Processor" option,
    /// or with <c>VIBESKUA_GPU_UI</c> set to 0 (1 forces the graphics card). Read once at startup.
    /// </summary>
    /// <remarks>
    /// The graphics card's driver is loaded in every process, about 85 MB for each client. These windows are simple and
    /// mostly still, so someone running many clients can have the processor draw them instead; it is opt-in, because it
    /// moves that drawing to a processor that may already be busy.
    /// </remarks>
    public static bool UseGpu { get; } = Environment.GetEnvironmentVariable("VIBESKUA_GPU_UI") switch
    {
        "1" => true,
        "0" => false,
        _ => !Skua.Core.Models.SettingsFileReader.ReadBool("shared", "DrawWindowsWithProcessor")
    };
}
