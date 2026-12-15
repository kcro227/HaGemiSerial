using System.Globalization;

namespace HaGemiSerial.App.ViewModels;

/// <summary>
/// Strongly-typed identifier for left Activity Bar navigation panels.
/// Replaces scattered magic integer indices across Views and ViewModels.
/// </summary>
public enum SidebarActivity
{
    Connections = 0,
    QuickCommands = 1,
    Protocols = 2,
    Files = 3,
    Highlights = 4,
    Settings = 5,
    Plugins = 6,
    Extensions = 7,
    About = 8,
    Waveform = 9,
}

public static class SidebarActivityParser
{
    public static bool TryParse(string? value, out SidebarActivity activity)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            activity = default;
            return false;
        }

        if (int.TryParse(value, CultureInfo.InvariantCulture, out var intVal))
        {
            var candidate = (SidebarActivity)intVal;
            if (Enum.IsDefined(candidate))
            {
                activity = candidate;
                return true;
            }

            activity = default;
            return false;
        }

        return Enum.TryParse(value, ignoreCase: true, out activity)
            && Enum.IsDefined(activity);
    }
}
