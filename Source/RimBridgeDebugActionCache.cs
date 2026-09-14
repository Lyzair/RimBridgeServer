using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using RimWorld;
using Verse;

namespace RimBridgeServer;

internal static class RimBridgeDebugActionCache
{
    private const int FormatVersion = 2;
    private const string CacheFolderName = "RimBridgeCache";
    private const string CacheFilePrefix = "debug-action-index-";
    private const string CacheFileExtension = ".tsv";
    private const char FieldSeparator = '\u001f';

    internal sealed class Entry
    {
        public string Path { get; set; }

        public string Label { get; set; }

        public string Category { get; set; }

        public string ActionType { get; set; }

        public bool HasChildren { get; set; }
    }

    internal sealed class Payload
    {
        public int FormatVersion { get; set; }

        public string Key { get; set; }

        public string GameVersion { get; set; }

        public string BuiltAtUtc { get; set; }

        public long BuildElapsedMs { get; set; }

        public int MaxDepth { get; set; }

        public int EntryCount { get; set; }

        [JsonIgnore]
        public List<Entry> Entries { get; set; }
    }

    public static string CacheDirectory => Path.Combine(GenFilePaths.ConfigFolderPath, CacheFolderName);

    public static string CachePath(string key)
    {
        return Path.Combine(CacheDirectory, CacheFilePrefix + key + CacheFileExtension);
    }

    public static string ComputeKey()
    {
        var builder = new StringBuilder();
        builder.Append(FormatVersion).Append('\n');
        builder.Append(VersionControl.CurrentVersionStringWithRev).Append('\n');

        foreach (var mod in LoadedModManager.RunningModsListForReading)
        {
            builder.Append(mod.PackageIdPlayerFacing).Append('\t');
            foreach (var stamp in AssemblyStamps(mod))
                builder.Append(stamp).Append('\t');
            builder.Append('\n');
        }

        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(builder.ToString()));
        return BitConverter.ToString(hash, 0, 12).Replace("-", string.Empty).ToLowerInvariant();
    }

    private static IEnumerable<string> AssemblyStamps(ModContentPack mod)
    {
        var root = mod?.RootDir;
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            yield break;

        IEnumerable<string> files;
        try
        {
            files = Directory.GetFiles(root, "*.dll", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal);
        }
        catch (Exception)
        {
            yield break;
        }

        foreach (var file in files)
        {
            var info = new FileInfo(file);
            yield return info.Name + ":" + info.Length.ToString(CultureInfo.InvariantCulture) + ":" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        }
    }

    public static Payload TryLoad(string key)
    {
        var path = CachePath(key);
        try
        {
            if (!File.Exists(path))
                return null;

            using var reader = new StreamReader(path);
            var headerLine = reader.ReadLine();
            if (string.IsNullOrEmpty(headerLine))
                return null;

            var payload = JsonConvert.DeserializeObject<Payload>(headerLine);
            if (payload == null || payload.FormatVersion != FormatVersion)
                return null;
            if (!string.Equals(payload.Key, key, StringComparison.Ordinal))
                return null;

            var entries = new List<Entry>(Math.Max(payload.EntryCount, 16));
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length == 0)
                    continue;

                var fields = line.Split(FieldSeparator);
                if (fields.Length < 5)
                    continue;

                entries.Add(new Entry
                {
                    Path = fields[0],
                    Label = fields[1],
                    Category = fields[2],
                    ActionType = fields[3],
                    HasChildren = fields[4] == "1"
                });
            }

            payload.Entries = entries;
            return payload;
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimBridge] Ignoring unreadable debug-action index cache at {path}: {ex.Message}");
            return null;
        }
    }

    public static void Save(string key, List<Entry> entries, long buildElapsedMilliseconds, int maxDepth)
    {
        if (entries == null)
            return;

        var path = CachePath(key);
        try
        {
            Directory.CreateDirectory(CacheDirectory);

            var header = new Payload
            {
                FormatVersion = FormatVersion,
                Key = key,
                GameVersion = VersionControl.CurrentVersionStringWithRev,
                BuiltAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                BuildElapsedMs = buildElapsedMilliseconds,
                MaxDepth = maxDepth,
                EntryCount = entries.Count
            };

            var temporaryPath = path + ".tmp";
            using (var writer = new StreamWriter(temporaryPath, append: false))
            {
                writer.WriteLine(JsonConvert.SerializeObject(header, Formatting.None));
                var skipped = 0;
                foreach (var entry in entries)
                {
                    if (IsUnwritable(entry.Path) || IsUnwritable(entry.Label) || IsUnwritable(entry.Category))
                    {
                        skipped++;
                        continue;
                    }

                    writer.Write(entry.Path);
                    writer.Write(FieldSeparator);
                    writer.Write(entry.Label);
                    writer.Write(FieldSeparator);
                    writer.Write(entry.Category);
                    writer.Write(FieldSeparator);
                    writer.Write(entry.ActionType);
                    writer.Write(FieldSeparator);
                    writer.WriteLine(entry.HasChildren ? '1' : '0');
                }

                if (skipped > 0)
                    Log.Warning($"[RimBridge] Left {skipped} debug-action entries out of the cache: their path or label contains the field separator or a newline.");
            }

            if (File.Exists(path))
                File.Delete(path);
            File.Move(temporaryPath, path);
            PruneStale(key);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimBridge] Could not write the debug-action index cache to {path}: {ex.Message}");
        }
    }

    private static bool IsUnwritable(string value)
    {
        return value != null
            && (value.IndexOf(FieldSeparator) >= 0 || value.IndexOf('\n') >= 0 || value.IndexOf('\r') >= 0);
    }

    public static void Delete(string key)
    {
        try
        {
            var path = CachePath(key);
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
        }
    }

    private static void PruneStale(string keepKey)
    {
        try
        {
            foreach (var file in Directory.GetFiles(CacheDirectory, CacheFilePrefix + "*" + CacheFileExtension))
            {
                if (!Path.GetFileName(file).Contains(keepKey))
                    File.Delete(file);
            }
        }
        catch (Exception)
        {
        }
    }
}
