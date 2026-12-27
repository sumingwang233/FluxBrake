using System.IO;
using System.Runtime.InteropServices;

namespace FluxBrake.Services;

public static class DiskSpaceGuardService
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailable,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    public static bool TryGetFreeBytes(string? path, out long freeBytes, out string rootLabel)
    {
        freeBytes = 0;
        rootLabel = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        string probeDir;
        try
        {
            var full = Path.GetFullPath(path.Trim());
            var root = Path.GetPathRoot(full);
            rootLabel = string.IsNullOrWhiteSpace(root) ? full : root.TrimEnd('\\');
            probeDir = Directory.Exists(full) ? full : (Path.GetDirectoryName(full) ?? full);
            while (!string.IsNullOrWhiteSpace(probeDir) && !Directory.Exists(probeDir))
            {
                var parent = Path.GetDirectoryName(probeDir);
                if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, probeDir, StringComparison.OrdinalIgnoreCase))
                    break;
                probeDir = parent;
            }
        }
        catch
        {
            probeDir = path.Trim();
            rootLabel = probeDir;
        }

        try
        {
            if (GetDiskFreeSpaceExW(probeDir, out var freeAvail, out _, out _))
            {
                freeBytes = freeAvail > long.MaxValue ? long.MaxValue : (long)freeAvail;
                return true;
            }
        }
        catch { }

        try
        {
            var root = Path.GetPathRoot(probeDir);
            if (!string.IsNullOrWhiteSpace(root))
            {
                var di = new DriveInfo(root);
                if (di.IsReady)
                {
                    freeBytes = di.AvailableFreeSpace;
                    rootLabel = di.Name.TrimEnd('\\');
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    public static (bool Ok, long FreeBytes, double FreeGb, string RootLabel) CheckTargetSpace(
        string? targetPath,
        double minFreeGb,
        bool enabled)
    {
        if (!enabled || minFreeGb <= 0)
            return (true, 0, 0, string.Empty);

        if (!TryGetFreeBytes(targetPath, out var freeBytes, out var rootLabel))
            return (true, 0, 0, string.Empty);

        var freeGb = freeBytes / (1024.0 * 1024.0 * 1024.0);
        return (freeGb >= minFreeGb, freeBytes, freeGb, rootLabel);
    }
}
