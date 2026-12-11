using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace CloudOrc.WorkspaceUI.Services;

/// <summary>
/// CloudOrc server sign-in MFA: the portal's code screen (CloudOrcOtpGate-v*.exe, started by a logon task) must be
/// the first thing a 2FA user sees. The panel usually starts a second or two before that screen; showing it first
/// and then hiding it for the code screen looked broken. So for an account on the server's 2FA list the panel waits:
///   - while the code screen runs in this session (it exits once the code is verified / the PC is confirmed);
///   - if the screen never starts (2FA not due, task failed) the panel shows after <see cref="NoGateGraceSeconds"/>.
/// Not on the list (MFA off, list stale) → no wait at all. Files are the gate's own (Program Files\CloudOrc\RdpOtpGate).
/// </summary>
public static class MfaGateWait
{
    public const int NoGateGraceSeconds = 8;
    /** The gate trusts the list only this fresh (RdpOtpGate ListMaxAgeMinutes). */
    private const int ListMaxAgeMinutes = 15;
    /** Upper bound: a code screen left open for a long time never keeps the panel away for good. */
    private const int MaxWaitMinutes = 30;

    /// <summary>True while the panel must stay hidden for the code screen.</summary>
    public static volatile bool Holding;

    private static string GateDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CloudOrc", "RdpOtpGate");

    private static string Sha256(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>This Windows account is on the server's fresh 2FA list (same check as the gate's InMfaList).</summary>
    public static bool InMfaList(string userName)
    {
        try
        {
            var file = new FileInfo(Path.Combine(GateDir, "mfa-users.txt"));
            if (!file.Exists || DateTime.UtcNow - file.LastWriteTimeUtc > TimeSpan.FromMinutes(ListMaxAgeMinutes)) return false;
            var mine = Sha256((userName ?? "").Trim().ToLowerInvariant());
            return File.ReadLines(file.FullName).Any(line => line.Trim() == mine);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The code screen is running in this session.</summary>
    public static bool GateRunning(int sessionId)
    {
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (p.SessionId == sessionId && p.ProcessName.StartsWith("CloudOrcOtpGate", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
        }
        catch
        {
            // fall through: not known → not running
        }
        return false;
    }

    /// <summary>
    /// Waits (off the UI thread) until the code screen is done. Returns at once when the account is not on the
    /// 2FA list.
    /// </summary>
    public static async Task WaitAsync(string userName, int sessionId)
    {
        var started = DateTime.UtcNow;
        var sawGate = false;
        while (true)
        {
            var running = GateRunning(sessionId);
            if (running) sawGate = true;
            var waited = DateTime.UtcNow - started;
            if (!running && sawGate)
            {
                Log.Write($"MFA code screen finished after {(int)waited.TotalSeconds}s; showing the panel.");
                return;
            }
            if (!running && waited.TotalSeconds >= NoGateGraceSeconds)
            {
                Log.Write("No MFA code screen in this session; showing the panel.");
                return;
            }
            if (waited.TotalMinutes >= MaxWaitMinutes)
            {
                Log.Write("MFA code screen still open after the wait limit; showing the panel.");
                return;
            }
            await Task.Delay(500).ConfigureAwait(false);
        }
    }
}
