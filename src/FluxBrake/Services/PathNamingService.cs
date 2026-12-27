using System.IO;
using System.Text.RegularExpressions;
using FluxBrake.Models;

namespace FluxBrake.Services;

public static partial class PathNamingService
{
    private static readonly char[] InvalidFileChars = Path.GetInvalidFileNameChars();
    private static readonly char[] InvalidPathChars = Path.GetInvalidPathChars();

    [GeneratedRegex("[A-Za-z]+")]
    private static partial Regex AsciiWordRegex();

    [GeneratedRegex(@"[.,;:!?""'()\[\]{}]")]
    private static partial Regex CommonPunctuationRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();

    public static string GetOutputRootBase(AppConfig cfg)
    {
        var template = cfg.OutputPathTemplate.Trim();
        var tokenIdx = template.IndexOf('{');
        var basePart = tokenIdx >= 0 ? template[..tokenIdx] : template;
        basePart = basePart.TrimEnd('\\', '/');
        if (string.IsNullOrWhiteSpace(basePart))
            return string.Empty;

        try
        {
            var full = Path.GetFullPath(basePart);
            if (!full.EndsWith(Path.DirectorySeparatorChar))
                full += Path.DirectorySeparatorChar;
            return full;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static bool IsInsideDirectory(string filePath, string dirWithTrailingSep)
    {
        if (string.IsNullOrWhiteSpace(dirWithTrailingSep))
            return false;
        try
        {
            var fullFile = Path.GetFullPath(filePath);
            return fullFile.StartsWith(dirWithTrailingSep, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static List<QueueItem> ScanInputs(IEnumerable<string> inputPaths, AppConfig cfg, out int skippedInOutputRoot)
    {
        skippedInOutputRoot = 0;
        var results = new List<QueueItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var excluded = new HashSet<string>(cfg.ExcludedExtensions.Select(NormalizeExt), StringComparer.OrdinalIgnoreCase);
        var included = new HashSet<string>(cfg.IncludedVideoExtensions.Select(NormalizeExt), StringComparer.OrdinalIgnoreCase);
        var outputRootBase = cfg.SkipOutputRootDuringScan ? GetOutputRootBase(cfg) : string.Empty;

        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = cfg.RecursiveScan,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var raw in inputPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var cleaned = raw.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(cleaned))
                continue;

            string fullPath;
            try { fullPath = Path.GetFullPath(cleaned); }
            catch { continue; }

            if (File.Exists(fullPath))
            {
                if (IsInsideDirectory(fullPath, outputRootBase))
                {
                    skippedInOutputRoot++;
                    continue;
                }
                var ext = NormalizeExt(Path.GetExtension(fullPath));
                if (excluded.Contains(ext) || !included.Contains(ext))
                    continue;
                if (seen.Add(fullPath))
                {
                    var parentDir = Path.GetDirectoryName(fullPath) ?? string.Empty;
                    var parentLeaf = GetLeafFolderName(parentDir);
                    results.Add(CreateQueueItem(fullPath, parentDir, parentLeaf, parentLeaf));
                }
            }
            else if (Directory.Exists(fullPath))
            {
                var droppedRoot = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var rootLeaf = GetLeafFolderName(droppedRoot);
                var files = new List<string>();
                try
                {
                    files.AddRange(Directory.EnumerateFiles(fullPath, "*", enumOptions));
                }
                catch
                {
                    continue;
                }

                files.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                {
                    if (IsInsideDirectory(file, outputRootBase))
                    {
                        skippedInOutputRoot++;
                        continue;
                    }
                    var ext = NormalizeExt(Path.GetExtension(file));
                    if (excluded.Contains(ext) || !included.Contains(ext))
                        continue;
                    if (!seen.Add(file))
                        continue;

                    var fileDir = Path.GetDirectoryName(file) ?? string.Empty;
                    var parentLeaf = GetLeafFolderName(fileDir);
                    var relFromRoot = Path.GetRelativePath(fullPath, fileDir);
                    string relDir;
                    if (string.IsNullOrWhiteSpace(relFromRoot) || relFromRoot == ".")
                        relDir = rootLeaf;
                    else if (!string.IsNullOrWhiteSpace(rootLeaf))
                        relDir = Path.Combine(rootLeaf, relFromRoot);
                    else
                        relDir = relFromRoot;

                    results.Add(CreateQueueItem(file, fullPath, parentLeaf, relDir));
                }
            }
        }

        return results;
    }

    private static QueueItem CreateQueueItem(string sourcePath, string droppedRoot, string parentLeaf, string relDir)
    {
        long bytes = 0;
        try { bytes = new FileInfo(sourcePath).Length; } catch { }
        return new QueueItem
        {
            SourcePath = sourcePath,
            DroppedRoot = droppedRoot,
            ParentFolderName = parentLeaf,
            RelativeDir = relDir,
            InputBytes = bytes,
            SizeSummary = FormatBytes(bytes)
        };
    }

    public static string FormatFileNameBase(string sourceFileNameWithoutExt, AppConfig cfg)
    {
        var s = sourceFileNameWithoutExt;
        if (cfg.ReplaceUnderscoreWithSpace)
            s = s.Replace('_', ' ');
        if (cfg.RemovePunctuation)
            s = CommonPunctuationRegex().Replace(s, " ");
        if (cfg.TitleCase)
        {
            s = AsciiWordRegex().Replace(s, m =>
            {
                var w = m.Value.ToLowerInvariant();
                return char.ToUpperInvariant(w[0]) + w[1..];
            });
        }
        s = MultiSpaceRegex().Replace(s, " ").Trim();
        if (string.IsNullOrWhiteSpace(s))
            s = sourceFileNameWithoutExt.Trim();
        return SanitizeFileName(s);
    }

    public static (string FinalPath, bool ShouldSkip) BuildOutputPath(
        QueueItem item,
        AppConfig cfg,
        HashSet<string>? reservedPaths = null)
    {
        var origStem = Path.GetFileNameWithoutExtension(item.SourcePath);
        var formattedStem = FormatFileNameBase(origStem, cfg);

        string targetDir;
        if (!cfg.AutoNaming || !cfg.AlwaysUseDefaultPath || string.IsNullOrWhiteSpace(cfg.OutputPathTemplate))
        {
            targetDir = item.SourceDirectory;
        }
        else
        {
            var expanded = cfg.OutputPathTemplate
                .Replace("{source_path}", item.SourceDirectory.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
                .Replace("{source_folder_name}", SanitizeRelativeFolder(item.ParentFolderName), StringComparison.OrdinalIgnoreCase)
                .Replace("{relative_dir}", SanitizeRelativePath(item.RelativeDir), StringComparison.OrdinalIgnoreCase)
                .Replace("{source}", formattedStem, StringComparison.OrdinalIgnoreCase);

            targetDir = CleanDirectoryPath(expanded, item.SourceDirectory);
        }

        string fileBase;
        if (!cfg.AutoNaming)
        {
            fileBase = origStem;
        }
        else
        {
            var fmt = string.IsNullOrWhiteSpace(cfg.FileNameFormat) ? "{source}" : cfg.FileNameFormat;
            fileBase = fmt
                .Replace("{source}", formattedStem, StringComparison.OrdinalIgnoreCase)
                .Replace("{width}", item.Width > 0 ? item.Width.ToString() : "w", StringComparison.OrdinalIgnoreCase)
                .Replace("{height}", item.Height > 0 ? item.Height.ToString() : "h", StringComparison.OrdinalIgnoreCase)
                .Replace("{codec}", cfg.VideoCodec.ToUpperInvariant(), StringComparison.OrdinalIgnoreCase)
                .Replace("{date}", DateTime.Now.ToString("yyyy-MM-dd"), StringComparison.OrdinalIgnoreCase);
            fileBase = SanitizeFileName(fileBase);
            if (string.IsNullOrWhiteSpace(fileBase))
                fileBase = formattedStem;
        }

        var ext = cfg.OutputExtension.StartsWith('.') ? cfg.OutputExtension : "." + cfg.OutputExtension;
        var candidate = Path.Combine(targetDir, fileBase + ext);

        var sameAsSource = string.Equals(
            SafeFullPath(candidate),
            SafeFullPath(item.SourcePath),
            StringComparison.OrdinalIgnoreCase);

        if (cfg.ConflictBehavior == "skip" && !sameAsSource)
        {
            var exists = File.Exists(candidate);
            reservedPaths?.Add(candidate);
            return (candidate, exists);
        }

        if (cfg.ConflictBehavior == "overwrite" && !sameAsSource)
        {
            reservedPaths?.Add(candidate);
            return (candidate, false);
        }

        var finalPath = candidate;
        var index = 1;
        while (sameAsSource || File.Exists(finalPath) || (reservedPaths is not null && reservedPaths.Contains(finalPath)))
        {
            finalPath = Path.Combine(targetDir, $"{fileBase}-{index}{ext}");
            sameAsSource = string.Equals(
                SafeFullPath(finalPath),
                SafeFullPath(item.SourcePath),
                StringComparison.OrdinalIgnoreCase);
            index++;
        }

        reservedPaths?.Add(finalPath);
        return (finalPath, false);
    }

    public static (bool Deleted, string? Message) TryDeleteSourceAfterSuccess(
        string sourcePath,
        string outputPath,
        bool enabled)
    {
        if (!enabled || string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(outputPath))
            return (false, null);

        if (string.Equals(SafeFullPath(sourcePath), SafeFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
            return (false, null);

        try
        {
            if (!File.Exists(outputPath) || new FileInfo(outputPath).Length <= 0)
                return (false, null);

            if (!File.Exists(sourcePath))
                return (false, null);

            File.Delete(sourcePath);
            return (true, LocalizationManager.T("LocMsgSourceDeleted", Path.GetFileName(sourcePath)));
        }
        catch (Exception ex)
        {
            return (false, LocalizationManager.T("LocMsgSourceDeleteFailed", Path.GetFileName(sourcePath), ex.Message));
        }
    }

    public static (bool HasData, int Count, long TotalInputBytes, long TotalOutputBytes, long SavedBytes, double PercentDelta, bool IsSmaller) CalculateTotalSizeSummary(IEnumerable<QueueItem> items)
    {
        var count = 0;
        long totalIn = 0;
        long totalOut = 0;
        foreach (var item in items)
        {
            if (item.State == QueueItemState.Completed && item.InputBytes > 0 && item.OutputBytes > 0)
            {
                count++;
                totalIn += item.InputBytes;
                totalOut += item.OutputBytes;
            }
        }

        if (count == 0 || totalIn <= 0)
            return (false, 0, 0, 0, 0, 0, true);

        var saved = totalIn - totalOut;
        var deltaPct = ((double)totalOut / totalIn - 1.0) * 100.0;
        return (true, count, totalIn, totalOut, saved, deltaPct, totalOut <= totalIn);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        var idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return idx == 0 ? $"{val:0} {units[idx]}" : $"{val:0.0} {units[idx]}";
    }

    private static string NormalizeExt(string ext)
        => ext.Trim().TrimStart('.').ToLowerInvariant();

    private static string GetLeafFolderName(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
            return string.Empty;
        var trimmed = dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.EndsWith(':'))
            return string.Empty;
        return Path.GetFileName(trimmed);
    }

    private static string SanitizeFileName(string name)
    {
        var chars = name.Select(c => InvalidFileChars.Contains(c) ? '_' : c).ToArray();
        return new string(chars).Trim().TrimEnd('.');
    }

    private static string SanitizeRelativeFolder(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;
        return SanitizeFileName(name);
    }

    private static string SanitizeRelativePath(string rel)
    {
        if (string.IsNullOrWhiteSpace(rel))
            return string.Empty;
        var parts = rel.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Select(SanitizeFileName)
            .Where(p => p.Length > 0 && p != ".");
        return string.Join(Path.DirectorySeparatorChar, parts);
    }

    private static string CleanDirectoryPath(string path, string fallback)
    {
        var chars = path.Select(c => InvalidPathChars.Contains(c) ? '_' : c).ToArray();
        var cleaned = new string(chars).Replace('/', '\\');
        if (cleaned.StartsWith(@"\\"))
            cleaned = @"\\" + Regex.Replace(cleaned[2..], @"\\{2,}", @"\");
        else
            cleaned = Regex.Replace(cleaned, @"\\{2,}", @"\");

        cleaned = cleaned.TrimEnd('\\');
        if (cleaned.EndsWith(':'))
            cleaned += @"\";
        try { return Path.GetFullPath(cleaned); }
        catch { return fallback; }
    }

    private static string SafeFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }
}
