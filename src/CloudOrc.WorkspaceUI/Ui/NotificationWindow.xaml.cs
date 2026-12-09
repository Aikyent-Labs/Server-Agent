using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CloudOrc.WorkspaceUI.Services;

namespace CloudOrc.WorkspaceUI.Ui;

/// <summary>
/// One alert as a small popup at the bottom-right of the screen (beside the rail, above the taskbar).
/// Never takes focus; closes by itself (paused while the mouse is on it). The alert itself stays in the
/// panel's Alerts list, so nothing is lost when the popup goes.
/// </summary>
public partial class NotificationWindow : Window
{
    private readonly DispatcherTimer _close = new();
    private readonly Action _viewDetails;

    public NotificationWindow(AlertItem alert, string brand, Action viewDetails)
    {
        InitializeComponent();
        _viewDetails = viewDetails;
        BrandText.Text = string.IsNullOrWhiteSpace(brand) ? "CloudOrc" : brand;
        TitleText.Text = alert.Title ?? "New alert";
        MessageText.Text = alert.Message ?? string.Empty;
        MessageText.Visibility = string.IsNullOrWhiteSpace(alert.Message) ? Visibility.Collapsed : Visibility.Visible;
        WhenText.Text = When(alert.CreatedAt);

        var look = NotificationLook.For(alert);
        IconCircle.Background = Brush(look.Strong);
        IconGlyph.Text = look.Glyph;
        TitleStrip.Background = Brush(look.Soft);
        TitleText.Foreground = Brush(look.TitleFg);
        Pill.Background = Brush(look.Soft);
        PillGlyph.Text = look.PillGlyph;
        PillGlyph.Foreground = Brush(look.Strong);
        PillText.Text = look.PillText;
        PillText.Foreground = Brush(look.TitleFg);

        _close.Interval = TimeSpan.FromSeconds(look.Seconds);
        _close.Tick += (_, _) => Close();
        MouseEnter += (_, _) => _close.Stop();
        MouseLeave += (_, _) => _close.Start();
        Closed += (_, _) => _close.Stop();
    }

    /// <summary>Shows the popup at the bottom-right of <paramref name="workArea"/>, left of the rail when it sits there.</summary>
    public void ShowAt(Rect workArea, double rightReserve)
    {
        Opacity = 0;
        Show();
        UpdateLayout();
        Left = workArea.Right - rightReserve - ActualWidth - 12;
        Top = workArea.Bottom - ActualHeight - 12;
        Opacity = 1;
        _close.Start();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnDetailsClick(object sender, RoutedEventArgs e)
    {
        Close();
        _viewDetails();
    }

    private static string When(DateTimeOffset? at) =>
        at is null || DateTimeOffset.UtcNow - at.Value < TimeSpan.FromMinutes(1) ? "Just now" : TimeText.Ago(at);

    private static SolidColorBrush Brush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}

/// <summary>Colours, icon, status pill and how long the popup stays, by alert severity.</summary>
public sealed record NotificationLook(string Strong, string Soft, string TitleFg, string Glyph, string PillGlyph, string PillText, int Seconds)
{
    public static NotificationLook For(AlertItem alert) => (alert.Severity ?? "info").ToLowerInvariant() switch
    {
        "success" or "ok" or "resolved" => new("#16A34A", "#ECFDF3", "#14532D", "", "", alert.Type == AlertTypes.PanelRestored ? "Running normally" : "Resolved", 10),
        "warning" or "warn" => new("#D97706", "#FFF7E6", "#7C2D12", "", "", "Needs a look", 12),
        "critical" or "error" => new("#DC2626", "#FEF2F2", "#7F1D1D", "", "", "Action needed", 20),
        _ => new("#2563EB", "#EAF2FF", "#1E3A8A", "", "", "New alert", 10),
    };
}

public static class AlertTypes
{
    /// <summary>Local alert: the panel came back by itself after it stopped (crash / hang / restart).</summary>
    public const string PanelRestored = "panel_restored";
}
