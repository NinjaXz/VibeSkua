using System;

namespace Skua.Shared.Avalonia.Utils;

/// <summary>How the app's own windows are drawn. The game draws itself and is not affected.</summary>
public static class UiRendering
{
    /// <summary>Whether to draw the windows with the graphics card; set <c>VIBESKUA_GPU_UI</c> to 1 to ask for it.</summary>
    /// <remarks>
    /// The graphics card's driver is loaded in every process, about 85 MB for each client. These windows are simple
    /// and mostly still, so the processor draws them unless the user asks otherwise.
    /// </remarks>
    public static bool UseGpu { get; } = Environment.GetEnvironmentVariable("VIBESKUA_GPU_UI") == "1";
}
