using System.Windows;

namespace CloudOrc.WorkspaceUI.Services;

public enum PanelMode
{
    /// <summary>Idle: only a slim edge handle is visible.</summary>
    Handle,

    /// <summary>Icon rail (hover / keyboard).</summary>
    Rail,

    /// <summary>Rail + one contextual panel.</summary>
    Expanded
}

/// <summary>Pure placement maths (unit-tested): always inside the monitor work area, never over the taskbar (RW-01).</summary>
public static class PanelLayout
{
    public const double HandleWidth = 10;
    public const double HandleHeight = 96;
    public const double RailWidth = 56;
    public const double PanelWidth = 390;
    public const double Margin = 8;
    /// <summary>Open panel height (owner: a little taller than the rail, not the whole screen); longer content scrolls.</summary>
    public const double MaxExpandedHeight = 540;
    public const double EdgeGap = 6;

    /// <summary>Logo + rail items + the hide/keep arrow at the bottom (it was cut off before) + padding.</summary>
    public const double RailItemHeight = 46;
    public static double RailHeight(int itemCount) => 58 + (itemCount + 1) * RailItemHeight + 12;

    public static Rect Compute(Rect workArea, PanelMode mode, bool leftSide, int railItemCount)
    {
        double width, height;
        switch (mode)
        {
            case PanelMode.Handle:
                width = HandleWidth;
                height = HandleHeight;
                break;
            case PanelMode.Rail:
                width = RailWidth;
                height = RailHeight(railItemCount);
                break;
            default:
                width = RailWidth + PanelWidth;
                height = Math.Max(RailHeight(railItemCount), Math.Min(MaxExpandedHeight, workArea.Height - 2 * Margin));
                break;
        }

        height = Math.Min(height, Math.Max(HandleHeight, workArea.Height - 2 * Margin));
        width = Math.Min(width, workArea.Width);
        // The rail and the open panel float a few pixels off the screen edge so all their corners show
        // rounded; the idle handle stays flush with the edge so it is easy to hit.
        var gap = mode == PanelMode.Handle ? 0 : EdgeGap;
        var left = leftSide ? workArea.Left + gap : workArea.Right - width - gap;
        var top = workArea.Top + Math.Max(Margin, (workArea.Height - height) / 2);
        if (top + height > workArea.Bottom - Margin) top = Math.Max(workArea.Top, workArea.Bottom - Margin - height);
        return new Rect(left, top, width, height);
    }
}

/// <summary>Pure auto-hide rule (§41, RW-01): collapse only when nothing important is open.</summary>
public static class AutoHidePolicy
{
    public static bool ShouldCollapse(bool pinned, bool mouseOver, bool keyboardFocusInside, bool modalOpen, bool criticalAlertShowing, bool remoteAssistanceActive, TimeSpan idleFor, TimeSpan delay) =>
        !pinned && !mouseOver && !keyboardFocusInside && !modalOpen && !criticalAlertShowing && !remoteAssistanceActive && idleFor >= delay;
}

/// <summary>Human-friendly relative time ("2 h ago").</summary>
public static class TimeText
{
    public static string Ago(DateTimeOffset? at, DateTimeOffset? now = null)
    {
        if (at is null) return "never";
        var d = (now ?? DateTimeOffset.UtcNow) - at.Value;
        if (d < TimeSpan.Zero) d = TimeSpan.Zero;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours} h ago";
        return $"{(int)d.TotalDays} d ago";
    }
}

/// <summary>Per-user "rail docked at the edge" choice (%LocalAppData%\CloudOrc\WorkspaceUI\rail.txt). Default: docked.</summary>
public static class RailPreference
{
    private static string FilePath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudOrc", "WorkspaceUI", "rail.txt");

    public static bool LoadDocked()
    {
        try { return !System.IO.File.Exists(FilePath) || System.IO.File.ReadAllText(FilePath).Trim() != "hidden"; }
        catch { return true; }
    }

    public static void SaveDocked(bool docked)
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
            System.IO.File.WriteAllText(FilePath, docked ? "docked" : "hidden");
        }
        catch
        {
            // a preference that cannot be saved is simply not remembered
        }
    }
}
