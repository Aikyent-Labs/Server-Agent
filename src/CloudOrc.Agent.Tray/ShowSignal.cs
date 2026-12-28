using System.Security.AccessControl;
using System.Security.Principal;

namespace CloudOrc.Agent.Tray;

/// <summary>
/// Lets a second start with <c>--show</c> (Start menu, installer) open the status window of the icon that already runs
/// in this Windows session.
/// </summary>
internal static class ShowSignal
{
    public const string Argument = "--show";

    private const string EventName = @"Local\CloudOrc.Agent.Tray.Show";

    /// <summary>Null when the event cannot be created: the icon still works, only "--show" from outside does not.</summary>
    public static EventWaitHandle? TryCreate(string name = EventName)
    {
        try
        {
            // The icon may have been started elevated by Setup and the Start menu runs normally: allow signed-in users.
            var security = new EventWaitHandleSecurity();
            security.AddAccessRule(new EventWaitHandleAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize,
                AccessControlType.Allow));
            security.AddAccessRule(new EventWaitHandleAccessRule(
                WindowsIdentity.GetCurrent().User!, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            return EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, name, out _, security);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            return null;
        }
    }

    public static bool Notify(string name = EventName)
    {
        try
        {
            using var signal = EventWaitHandle.OpenExisting(name);
            return signal.Set();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }
}
