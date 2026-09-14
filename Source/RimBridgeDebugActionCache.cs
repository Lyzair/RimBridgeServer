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
    private const int FormatVersion = 3;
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
            builder.Append(ContentStamp(mod)).Append('\n');
        }

        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(builder.ToString()));
        return BitConverter.ToString(hash, 0, 12).Replace("-", string.Empty).ToLowerInvariant();
    }

    private static readonly string[] IndexRelevantExtensions = { ".xml", ".dll" };

    /// <summary>
    /// Fingerprints the mod content the debug-action tree is actually built from, by hashing file
    /// bytes rather than file metadata.
    ///
    /// Metadata is the wrong input here because the game rewrites files while it loads: twelve mods
    /// in this list rewrite their Version.txt with byte-identical content and a fresh timestamp,
    /// and they do it after the cache for the current key has been written. A stamp that reads
    /// LastWriteTime therefore observes a newer value on every run than the run that built the
    /// cache, so the key never repeats and the cache can never hit. Content hashing is invariant to
    /// a rewrite that does not change bytes, which covers that case and any other mod that touches
    /// its own files during load.
    ///
    /// Only .xml and .dll are read: defs are XML and debug actions are C#, so those two extensions
    /// are what the index is built from. Hashing everything a mod ships costs 16.19 GiB and 13.7s
    /// on this mod list, against 0.81 GiB and 1.28s for this subset - and the difference is
    /// textures and audio, which cannot change the tree.
    ///
    /// Relative paths are hashed alongside the bytes, in sorted order, so that adding, removing or
    /// renaming a def is caught as well as editing one.
    /// </summary>
    private static string ContentStamp(ModContentPack mod)
    {
        var root = mod?.RootDir;
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            return "absent";

        try
        {
            var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                .Where(IsIndexRelevant)
                .OrderBy(file => file, StringComparer.Ordinal)
                .ToList();

            using var sha = SHA256.Create();
            var buffer = new byte[65536];

            foreach (var file in files)
            {
                var relative = file.Length > root.Length ? file.Substring(root.Length) : file;
                var pathBytes = Encoding.UTF8.GetBytes(relative + "\n");
                sha.TransformBlock(pathBytes, 0, pathBytes.Length, null, 0);

                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    sha.TransformBlock(buffer, 0, read, null, 0);
            }

            sha.TransformFinalBlock(new byte[0], 0, 0);
            return files.Count.ToString(CultureInfo.InvariantCulture)
                + ":" + BitConverter.ToString(sha.Hash, 0, 12).Replace("-", string.Empty).ToLowerInvariant();
        }
        catch (Exception)
        {
            return "unreadable";
        }
    }

    private static bool IsIndexRelevant(string file)
    {
        var extension = Path.GetExtension(file);
        if (string.IsNullOrEmpty(extension))
            return false;

        foreach (var candidate in IndexRelevantExtensions)
        {
            if (string.Equals(extension, candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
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
