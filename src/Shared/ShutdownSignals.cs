using System.Diagnostics;
using System.Security.Principal;

// Shared with the MSI helper compiled by the Windows .NET Framework compiler.
namespace Kugutsu.Hosting
{
    internal static class ShutdownSignals
    {
        internal static string AppName() { return @"Local\Kugutsu-Shutdown-" + SessionSuffix(); }

        internal static string ProxyName(int pid)
        {
            return @"Local\Kugutsu-Proxy-Shutdown-" + SessionSuffix() + "-" + pid;
        }

        internal static string SessionSuffix()
        {
            using (var identity = WindowsIdentity.GetCurrent())
            using (var process = Process.GetCurrentProcess())
            {
                var sid = identity.User;
                if (sid == null) { throw new System.InvalidOperationException("No user SID."); }
                return sid.Value + "-" + process.SessionId;
            }
        }
    }
}
