using CloudOrc.WorkspaceUI.Services;

namespace CloudOrc.WorkspaceUI.Ui;

/// <summary>One line of the Transfer center: a file going to / coming from the user's PC.</summary>
public sealed class TransferVm : ObservableObject
{
    private string _id = string.Empty;
    private double _percent;
    private string _statusText = string.Empty;
    private string _tone = "muted";
    private bool _running;
    private bool _canRetry;
    private bool _canCancel;

    public required bool Upload { get; init; }
    public required string FileName { get; init; }
    public required long SizeBytes { get; init; }

    /// <summary>Where the bytes are read from / written to (PC side is \\tsclient\X\...).</summary>
    public string Source { get; init; } = string.Empty;
    public string Target { get; init; } = string.Empty;

    public string ServerPath => Upload ? Target : Source;
    public string ClientPath => Upload ? Source : Target;

    public string Id { get => _id; set => Set(ref _id, value); }
    public CancellationTokenSource? Cts { get; set; }
    public bool ScanRequired { get; set; }

    public string Glyph => Upload ? "\uE898" : "\uE896"; // upload / download arrow
    public string DirectionText => Upload ? "To workspace" : "To my PC";
    public string SizeText => BackupText.Bytes(SizeBytes);

    public double Percent { get => _percent; set => Set(ref _percent, value); }
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }
    public string Tone { get => _tone; set => Set(ref _tone, value); }
    public bool Running { get => _running; set => Set(ref _running, value); }
    public bool CanRetry { get => _canRetry; set => Set(ref _canRetry, value); }
    public bool CanCancel { get => _canCancel; set => Set(ref _canCancel, value); }

    public void Show(string text, string tone, bool running = false, bool canCancel = false, bool canRetry = false)
    {
        StatusText = text;
        Tone = tone;
        Running = running;
        CanCancel = canCancel;
        CanRetry = canRetry;
    }

    public void ShowProgress(long done)
    {
        Percent = SizeBytes <= 0 ? 100 : Math.Min(100, done * 100.0 / SizeBytes);
        Show($"{(Upload ? "Uploading" : "Saving")} {Percent:0}% · {BackupText.Bytes(done)} of {SizeText}", "run", running: true, canCancel: true);
    }

    /// <summary>A transfer from the history (earlier in this or another session).</summary>
    public static TransferVm FromHistory(TransferDto t)
    {
        var vm = new TransferVm { Upload = t.Direction == "UPLOAD", FileName = t.FileName, SizeBytes = t.SizeBytes, Id = t.Id };
        vm.Percent = t.Status == "COMPLETED" ? 100 : t.SizeBytes > 0 ? Math.Min(100, t.BytesDone * 100.0 / t.SizeBytes) : 0;
        switch (t.Status)
        {
            case "COMPLETED":
                vm.Show(Done(t.ScanState), "ok");
                break;
            case "BLOCKED":
                vm.Show(t.Message ?? "Blocked by policy", "bad");
                break;
            case "CANCELLED":
                vm.Show("Cancelled", "muted");
                break;
            case "FAILED":
            case "RUNNING":
            case "SCANNING":
                vm.Show("Stopped before it finished", "warn");
                break;
            default:
                vm.Show("Not started", "muted");
                break;
        }

        return vm;
    }

    public static string Done(string? scanState) => scanState switch
    {
        "CLEAN" => "Done · scanned, no threats",
        "UNAVAILABLE" => "Done · not scanned (no scanner on this server)",
        _ => "Done"
    };
}
