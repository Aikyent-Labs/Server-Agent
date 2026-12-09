using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CloudOrc.WorkspaceUI.Services;

namespace CloudOrc.WorkspaceUI.Ui;

/// <summary>
/// Transfer center (handoff v1.2 §32, Files tab): move files between the user's own PC and their
/// workspace. The backend decides every transfer (policy, type, size, own workspace, protected folders,
/// step-up) and records it; the panel copies in chunks with progress, Cancel and Retry (resume), and
/// scans uploads. The PC is reached through the session's shared drives (\\tsclient\X).
/// </summary>
public partial class ShellWindow
{
    private readonly ObservableCollection<TransferVm> _transfers = [];
    private bool _transfersLoaded;

    private void InitTransfers()
    {
        TransfersList.ItemsSource = _transfers;
        _transfers.CollectionChanged += (_, _) => NoTransfersText.Visibility = _transfers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _ = Task.Run(TransferEngine.BrowserFolder).ContinueWith(t =>
        {
            _browserSession = t.Result is not null;
            if (_browserSession) Dispatcher.BeginInvoke(UpdateFilesCard);
        }, TaskScheduler.Default);
    }

    /// <summary>TSPlus HTML5 (browser) session: transfers go through the browser (\\tsclient\WebFile).</summary>
    private bool _browserSession;

    /// <summary>Files tab opened: check the PC's drives and show the recent transfers (once).</summary>
    private async Task LoadTransfersAsync()
    {
        if (_transfersLoaded) return;
        try
        {
            var list = await _c.Api.TransfersAsync(CancellationToken.None);
            _transfersLoaded = true;
            foreach (var t in list.Transfers.Where(t => _transfers.All(x => x.Id != t.Id)))
            {
                _transfers.Add(TransferVm.FromHistory(t));
            }
        }
        catch (WorkspaceApiException ex)
        {
            Log.Write($"transfers: {ex.Code}");
        }
    }

    /// <summary>The PC's drives shared into this session, or null when the connection does not share them.</summary>
    private static async Task<IReadOnlyList<string>?> PcDrivesAsync()
    {
        var drives = await Task.Run(TransferEngine.PcDrives);
        return drives.Count > 0 ? drives : null;
    }

    private async Task<string?> WorkspaceFolderAsync()
    {
        FilesWorkspace? ws = null;
        try { ws = await _c.Api.FilesWorkspaceAsync(CancellationToken.None); }
        catch (WorkspaceApiException ex) { Log.Write($"files workspace: {ex.Code}"); }
        if (ws is null || (ws.WorkspaceRoot is null && ws.VirtualDrive is null))
        {
            ShowToast("No workspace folder is set up for you on this server. Contact support.");
            return null;
        }

        var folder = StartFolder(ws);
        return folder == Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) ? null : folder;
    }

    // ------------------------------------------------------------------ PC -> workspace

    private async void OnUploadClick(object sender, RoutedEventArgs e)
    {
        var drives = await PcDrivesAsync();
        var web = drives is null ? await Task.Run(TransferEngine.BrowserFolder) : null;
        if (web is not null)
        {
            // Browser (HTML5) session: the browser uploads into \\tsclient\WebFile; the panel then moves the file
            // into the workspace through the same policy check, scan and audit as a drive upload.
            var uploaded = await Task.Run(() => { try { return Directory.EnumerateFiles(web).Any(); } catch { return false; } });
            if (!uploaded)
            {
                ShowToast("First upload the file with your browser: use the upload button in the top menu of this browser window. Then click Upload from my PC again and choose it.");
                return;
            }

            drives = [web];
        }

        if (drives is null)
        {
            // Without shared drives the panel cannot read the PC (Windows keeps the PC's files out of the session).
            // Two different causes: the server does not allow PC drive sharing at all (only CloudOrc can turn it
            // on - reconnecting would not help), or this connection was opened without sharing the drives.
            ShowToast(_c.Caps?.Files.DriveRedirection == false
                ? "Upload from your PC needs PC drive sharing, which is turned off for this server. Ask CloudOrc support to turn it on. You can still save files to your PC."
                : "To upload, reconnect with the CloudOrc RDP file from the portal (it shares your PC's drives), then try again.");
            return;
        }

        var folder = await WorkspaceFolderAsync();
        if (folder is null) return;

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a file on your PC to upload to your workspace",
            CheckFileExists = true,
            Multiselect = false,
            InitialDirectory = drives[0]
        };
        if (dlg.ShowDialog(this) != true) return;
        if (!TransferEngine.IsPcPath(dlg.FileName))
        {
            ShowToast("Choose a file on your own PC (the drives of your PC under This PC).");
            return;
        }

        var name = Path.GetFileName(dlg.FileName);
        var vm = new TransferVm
        {
            Upload = true,
            FileName = name,
            SizeBytes = new FileInfo(dlg.FileName).Length,
            Source = dlg.FileName,
            Target = TransferEngine.UniqueTarget(folder, name)
        };
        _transfers.Insert(0, vm);
        await AuthorizeAndRunAsync(vm);
    }

    // ------------------------------------------------------------------ workspace -> PC

    private async void OnSaveToPcClick(object sender, RoutedEventArgs e)
    {
        var drives = await PcDrivesAsync();
        if (drives is null)
        {
            var web = await Task.Run(TransferEngine.BrowserFolder);
            if (web is not null)
            {
                await SaveToBrowserAsync(web);
                return;
            }

            // No shared drives and not a browser session: send a one-time download link to the user's email.
            OnSendFileClick(sender, e);
            return;
        }

        var folder = await WorkspaceFolderAsync();
        if (folder is null) return;

        var pick = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a file from your workspace to save on your PC",
            CheckFileExists = true,
            Multiselect = false,
            InitialDirectory = folder
        };
        if (pick.ShowDialog(this) != true) return;
        var save = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Where on your PC?",
            FileName = Path.GetFileName(pick.FileName),
            InitialDirectory = drives[0],
            OverwritePrompt = true
        };
        if (save.ShowDialog(this) != true) return;
        if (!TransferEngine.IsPcPath(save.FileName))
        {
            ShowToast("Choose a folder on your own PC (the drives of your PC under This PC).");
            return;
        }

        var vm = new TransferVm
        {
            Upload = false,
            FileName = Path.GetFileName(pick.FileName),
            SizeBytes = new FileInfo(pick.FileName).Length,
            Source = pick.FileName,
            Target = save.FileName
        };
        _transfers.Insert(0, vm);
        await AuthorizeAndRunAsync(vm);
    }

    /// <summary>
    /// Browser (HTML5) session: copy the chosen workspace file into \\tsclient\WebFile - the TSPlus web client
    /// then offers it as a download in the user's own browser. No email. Same policy check and audit.
    /// </summary>
    private async Task SaveToBrowserAsync(string web)
    {
        var folder = await WorkspaceFolderAsync();
        if (folder is null) return;
        var pick = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a file from your workspace to download to your PC",
            CheckFileExists = true,
            Multiselect = false,
            InitialDirectory = folder
        };
        if (pick.ShowDialog(this) != true) return;

        var name = Path.GetFileName(pick.FileName);
        var vm = new TransferVm
        {
            Upload = false,
            FileName = name,
            SizeBytes = new FileInfo(pick.FileName).Length,
            Source = pick.FileName,
            Target = TransferEngine.UniqueTarget(web, name)
        };
        _transfers.Insert(0, vm);
        await AuthorizeAndRunAsync(vm);
        if (File.Exists(vm.Target)) ShowToast($"\"{name}\" is ready: your browser shows it in its file list - click it to save it on your PC.");
    }

    // ------------------------------------------------------------------ decide -> (step-up) -> copy

    /// <summary>Asks the backend (policy); on a block the line shows why; on step-up the code is asked first.</summary>
    private async Task AuthorizeAndRunAsync(TransferVm vm)
    {
        vm.Show("Checking…", "muted");
        TransferDto t;
        try
        {
            t = (await _c.Api.RequestTransferAsync(vm.Upload ? "UPLOAD" : "DOWNLOAD", vm.FileName, vm.SizeBytes, vm.ServerPath, vm.ClientPath, CancellationToken.None)).Transfer;
        }
        catch (WorkspaceApiException ex)
        {
            vm.Show(ex.Message, "bad", canRetry: true);
            return;
        }

        vm.Id = t.Id;
        vm.ScanRequired = t.ScanRequired;
        switch (t.Status)
        {
            case "BLOCKED":
                vm.Show(t.Message ?? "Blocked by policy", "bad");
                return;
            case "MFA_REQUIRED":
                await StepUpAsync(vm);
                return;
            default:
                await RunAsync(vm);
                return;
        }
    }

    private async Task StepUpAsync(TransferVm vm)
    {
        try
        {
            var r = await _c.Api.RequestTransferOtpAsync(vm.Id, CancellationToken.None);
            ShowToast(r.Message ?? "A verification code was emailed to you.");
        }
        catch (WorkspaceApiException ex)
        {
            vm.Show(ex.Message, "bad", canRetry: true);
            return;
        }

        vm.Show("Waiting for the verification code…", "warn", canCancel: true);
        OtpTitle.Text = $"Verify to transfer {vm.FileName}";
        OtpInput.Text = string.Empty;
        _otpAction = async otp =>
        {
            try
            {
                await _c.Api.VerifyTransferOtpAsync(vm.Id, otp, CancellationToken.None);
                await RunAsync(vm);
            }
            catch (WorkspaceApiException ex)
            {
                vm.Show(ex.Message, "bad", canRetry: true);
            }
        };
        OtpOverlay.Visibility = Visibility.Visible;
        OtpInput.Focus();
    }

    /// <summary>Copies (resuming a part left by an earlier attempt), scans uploads, reports every state.</summary>
    private async Task RunAsync(TransferVm vm)
    {
        try
        {
            await ReportAsync(vm, "RUNNING", TransferEngine.ResumeOffset(vm.Target));
        }
        catch (WorkspaceApiException ex) when (ex.Code == "TRANSFER_EXPIRED")
        {
            await AuthorizeAndRunAsync(vm); // the grant ran out: ask again, the copy still resumes
            return;
        }
        catch (WorkspaceApiException ex)
        {
            vm.Show(ex.Message, "bad", canRetry: true);
            return;
        }

        vm.Cts = new CancellationTokenSource();
        var ct = vm.Cts.Token;
        long lastReported = 0;
        var lastAt = DateTime.UtcNow;
        var progress = new Progress<long>(done =>
        {
            vm.ShowProgress(done);
            // keep the record up to date without flooding the backend
            if (done - lastReported >= Math.Max(vm.SizeBytes / 10, 1) || DateTime.UtcNow - lastAt > TimeSpan.FromSeconds(5))
            {
                lastReported = done;
                lastAt = DateTime.UtcNow;
                _ = ReportQuietlyAsync(vm, "RUNNING", done);
            }
        });

        try
        {
            vm.ShowProgress(TransferEngine.ResumeOffset(vm.Target));
            await Task.Run(() => TransferEngine.CopyAsync(vm.Source, vm.Target, progress, ct), ct);
        }
        catch (OperationCanceledException)
        {
            vm.Show($"Cancelled at {vm.Percent:0}% · Retry continues from there", "muted", canRetry: true);
            await ReportQuietlyAsync(vm, "CANCELLED", TransferEngine.ResumeOffset(vm.Target));
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"transfer {vm.Id}: {ex.Message}");
            vm.Show($"Stopped at {vm.Percent:0}%: {ex.Message} Retry continues from there.", "bad", canRetry: true);
            await ReportQuietlyAsync(vm, "FAILED", TransferEngine.ResumeOffset(vm.Target), reasonCode: "COPY_FAILED");
            return;
        }

        if (!vm.ScanRequired)
        {
            vm.Percent = 100;
            vm.Show("Done · saved on your PC", "ok");
            await ReportQuietlyAsync(vm, "COMPLETED", vm.SizeBytes);
            return;
        }

        vm.Show("Scanning for threats…", "run", running: true);
        await ReportQuietlyAsync(vm, "SCANNING", vm.SizeBytes);
        var scan = await TransferEngine.ScanAsync(vm.Target, CancellationToken.None);
        if (scan == ScanResult.Threat)
        {
            try { File.Delete(vm.Target); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Write($"remove threat: {ex.Message}"); }
            vm.Show("A threat was found in this file, so it was removed.", "bad");
            await ReportQuietlyAsync(vm, "BLOCKED", vm.SizeBytes, scanState: "THREAT");
            return;
        }

        vm.Percent = 100;
        var state = scan == ScanResult.Clean ? "CLEAN" : "UNAVAILABLE";
        vm.Show(TransferVm.Done(state) + " · in " + BackupTextShown(vm.Target), "ok");
        await ReportQuietlyAsync(vm, "COMPLETED", vm.SizeBytes, scanState: state);
    }

    private static string BackupTextShown(string path)
    {
        var i = path.IndexOf("\\CloudDrive", StringComparison.OrdinalIgnoreCase);
        return i >= 0 ? path[(i + 1)..] : Path.GetFileName(Path.GetDirectoryName(path) ?? path);
    }

    private Task ReportAsync(TransferVm vm, string status, long bytes, string? scanState = null, string? reasonCode = null) =>
        _c.Api.UpdateTransferAsync(vm.Id, status, bytes, scanState, reasonCode, CancellationToken.None);

    private async Task ReportQuietlyAsync(TransferVm vm, string status, long bytes, string? scanState = null, string? reasonCode = null)
    {
        try { await ReportAsync(vm, status, bytes, scanState, reasonCode); }
        catch (WorkspaceApiException ex) { Log.Write($"transfer {vm.Id} {status}: {ex.Code}"); }
    }

    private async void OnTransferCancelClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TransferVm vm) return;
        if (vm.Running && vm.Cts is not null)
        {
            vm.Cts.Cancel();
            return;
        }

        // waiting for the step-up code
        OtpOverlay.Visibility = Visibility.Collapsed;
        _otpAction = null;
        vm.Show("Cancelled", "muted");
        await ReportQuietlyAsync(vm, "CANCELLED", 0);
    }

    private async void OnTransferRetryClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TransferVm vm) return;
        if (string.IsNullOrEmpty(vm.Id)) await AuthorizeAndRunAsync(vm);
        else await RunAsync(vm);
    }
}
