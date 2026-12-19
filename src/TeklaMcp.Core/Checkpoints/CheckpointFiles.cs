using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Checkpoints;

/// <summary>
/// Checkpoints on disk (fork lot 5): a copy of the SAVED model folder — the database, attributes
/// and drawings — under <c>%LOCALAPPDATA%\TeklaMcp\checkpoints\&lt;model&gt;\&lt;id&gt;</c>
/// (or <see cref="RootEnvironmentVariable"/>). Outputs (plot files, reports, logs, NC) and
/// reference files (IFC, DWG, PDF) are left out: they are not the model and can weigh gigabytes.
/// A manifest (<see cref="ManifestName"/>) says which model the copy belongs to. Restoring
/// replaces exactly the copied set in the model folder and leaves the excluded files alone.
/// </summary>
public static class CheckpointFiles
{
    public const string RootEnvironmentVariable = "TEKLA_MCP_CHECKPOINT_ROOT";
    public const string ManifestName = "tekla-mcp-checkpoint.txt";

    /// <summary>A copy above this size is refused (a model folder that big holds something else).</summary>
    public const long MaxBytes = 4L * 1024 * 1024 * 1024;

    public static readonly string[] ExcludedFolders =
        { "PlotFiles", "logs", "Reports", "NC_dstv", "NC_files", "IFC", "DWG", "Analysis", "backup", ".tekla-mcp" };

    public static readonly string[] ExcludedExtensions =
        { ".ifc", ".ifczip", ".ifcxml", ".dwg", ".dxf", ".pdf", ".log", ".tmp", ".lock", ".lck", ".bak", ".zip" };

    public static string Root()
    {
        string? configured = null;
        try { configured = Environment.GetEnvironmentVariable(RootEnvironmentVariable); } catch { /* defaults */ }
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured!.Trim());
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) local = Path.GetTempPath();
        return Path.Combine(local, "TeklaMcp", "checkpoints");
    }

    public static string FolderFor(string root, string modelName, string id) =>
        Path.Combine(root, Safe(modelName), id);

    public static string NewId(DateTime now, string kind) =>
        now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + (kind == "manual" ? "" : "-" + kind);

    /// <summary>The model folder's files that a checkpoint holds, relative paths.</summary>
    public static List<string> Select(string modelFolder)
    {
        var root = Path.GetFullPath(modelFolder);
        var list = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = file.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (IsExcluded(relative)) continue;
            list.Add(relative);
        }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    public static bool IsExcluded(string relative)
    {
        var parts = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return true;
        for (var i = 0; i < parts.Length - 1; i++)
            if (ExcludedFolders.Any(f => string.Equals(f, parts[i], StringComparison.OrdinalIgnoreCase))) return true;
        var name = parts[parts.Length - 1];
        if (string.Equals(name, ManifestName, StringComparison.OrdinalIgnoreCase)) return true;
        var ext = Path.GetExtension(name);
        return ExcludedExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
    }

    public static long SizeOf(string folder, IEnumerable<string> relatives) =>
        relatives.Sum(r => new FileInfo(Path.Combine(folder, r)).Length);

    /// <summary>Copies the files (read with sharing, Tekla keeps some of them open) into a NEW folder.</summary>
    public static void Copy(string fromFolder, IEnumerable<string> relatives, string toFolder)
    {
        if (Directory.Exists(toFolder) && Directory.EnumerateFileSystemEntries(toFolder).Any())
            throw new IOException("The checkpoint folder already exists and is not empty: " + toFolder);
        foreach (var relative in relatives)
            CopyOne(Path.Combine(fromFolder, relative), Path.Combine(toFolder, relative));
    }

    /// <summary>
    /// Puts the checkpoint back into the model folder: every file of the copied set that is not in
    /// the checkpoint is deleted (drawings created since, …), every checkpoint file is copied over.
    /// Excluded folders and types are not touched. The model must be CLOSED in Tekla.
    /// </summary>
    public static void Restore(string checkpointFolder, string modelFolder)
    {
        var wanted = Select(checkpointFolder);
        var wantedSet = new HashSet<string>(wanted, StringComparer.OrdinalIgnoreCase);
        foreach (var current in Select(modelFolder))
            if (!wantedSet.Contains(current))
                Retry(() => File.Delete(Path.Combine(modelFolder, current)));
        foreach (var relative in wanted)
            CopyOne(Path.Combine(checkpointFolder, relative), Path.Combine(modelFolder, relative));
    }

    private static void CopyOne(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        Retry(() =>
        {
            using (var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
            using (var target = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                source.CopyTo(target);
            File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
        });
    }

    /// <summary>Tekla releases files a moment after closing a model: a few short retries.</summary>
    private static void Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(300);
            }
            catch (UnauthorizedAccessException) when (attempt < 10)
            {
                Thread.Sleep(300);
            }
        }
    }

    // ------------------------------------------------------------------ manifest ----

    public static void WriteManifest(CheckpointInfo info)
    {
        var b = info.Balance;
        var lines = new List<string>
        {
            "id=" + info.Id,
            "kind=" + info.Kind,
            "modelName=" + info.ModelName,
            "modelPath=" + info.ModelPath,
            "createdAt=" + info.CreatedAt,
            "comment=" + (info.Comment ?? "").Replace("\r", " ").Replace("\n", " "),
            "files=" + info.Files.ToString(CultureInfo.InvariantCulture),
            "bytes=" + info.Bytes.ToString(CultureInfo.InvariantCulture),
        };
        if (b != null)
        {
            lines.Add("parts=" + b.Parts.ToString(CultureInfo.InvariantCulture));
            lines.Add("boltGroups=" + b.BoltGroups.ToString(CultureInfo.InvariantCulture));
            lines.Add("welds=" + b.Welds.ToString(CultureInfo.InvariantCulture));
            if (b.WeightKg.HasValue && b.WeightComplete)
                lines.Add("weightKg=" + b.WeightKg.Value.ToString("0.###", CultureInfo.InvariantCulture));
        }
        File.WriteAllLines(Path.Combine(info.Folder, ManifestName), lines, new UTF8Encoding(false));
    }

    public static CheckpointInfo? ReadManifest(string folder)
    {
        var path = Path.Combine(folder, ManifestName);
        if (!File.Exists(path)) return null;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadAllLines(path))
        {
            var eq = line.IndexOf('=');
            if (eq > 0) values[line.Substring(0, eq)] = line.Substring(eq + 1);
        }
        string Get(string k) => values.TryGetValue(k, out var v) ? v : "";
        int Int(string k) => int.TryParse(Get(k), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
        var info = new CheckpointInfo
        {
            Id = Get("id"), Kind = Get("kind"), ModelName = Get("modelName"), ModelPath = Get("modelPath"),
            CreatedAt = Get("createdAt"), Comment = Get("comment"), Folder = folder, Files = Int("files"),
            Bytes = long.TryParse(Get("bytes"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) ? bytes : 0,
        };
        if (values.ContainsKey("parts"))
            info.Balance = new ModelBalance
            {
                Parts = Int("parts"), BoltGroups = Int("boltGroups"), Welds = Int("welds"),
                WeightKg = double.TryParse(Get("weightKg"), NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ? w : (double?)null,
                WeightComplete = values.ContainsKey("weightKg"),
            };
        return info;
    }

    /// <summary>Checkpoints of one model (by its folder), newest first.</summary>
    public static List<CheckpointInfo> List(string root, string modelName, string modelPath)
    {
        var folder = Path.Combine(root, Safe(modelName));
        if (!Directory.Exists(folder)) return new List<CheckpointInfo>();
        return Directory.EnumerateDirectories(folder)
            .Select(ReadManifest)
            .Where(i => i != null && ModelPaths.Same(i.ModelPath, modelPath))
            .Select(i => i!)
            .OrderByDescending(i => i.Id, StringComparer.Ordinal)
            .ToList();
    }

    private static string Safe(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in string.IsNullOrWhiteSpace(name) ? "model" : name.Trim())
            sb.Append(invalid.Contains(c) ? '_' : c);
        return sb.ToString();
    }
}
