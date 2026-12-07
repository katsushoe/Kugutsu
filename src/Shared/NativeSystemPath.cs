namespace Kugutsu.Hosting;

/// <summary>
/// Maps canonical %windir%\System32 paths to the alias a 32-bit process must use to reach the native files.
/// WOW64 redirects System32 to SysWOW64 for 32-bit processes, which hides 64-bit-only files such as conhost.exe.
/// </summary>
internal static class NativeSystemPath
{
    /// <summary>Returns the path to open or start; settings and process identities keep the canonical path.</summary>
    public static string ForAccess(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (Environment.Is64BitProcess || !Environment.Is64BitOperatingSystem) { return path; }
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrEmpty(windows)) { return path; }
        var system32 = Path.Combine(windows, "System32") + Path.DirectorySeparatorChar;
        return path.StartsWith(system32, StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(windows, "Sysnative", path[system32.Length..])
            : path;
    }
}
