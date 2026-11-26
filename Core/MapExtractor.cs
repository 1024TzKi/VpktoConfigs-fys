using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SteamDatabase.ValvePak;
using ValveResourceFormat;
using ValveResourceFormat.ResourceTypes;

namespace VpkToConfigs.Core;

internal static class MapExtractor
{
    private static readonly Regex VolumeVpkRegex = new(@"_\d{3}\.vpk$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PublishTitleRegex = new(@"""title""\s+""((?:\\.|[^""\\])*)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PublishTimeUnixRegex = new(@"""publish_time""\s+""(\d+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PublishTimeReadableRegex = new(@"""publish_time_readable""\s+""([^""]*)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Reads the "title" (and publish_time) from publish_data.txt inside a map folder if present.
    /// </summary>
    public static (string? Title, long PublishTimeUnix, string PublishTimeReadable) ReadPublishData(string folderPath)
    {
        var file = Path.Combine(folderPath, "publish_data.txt");
        if (!File.Exists(file))
        {
            return (null, 0, string.Empty);
        }

        try
        {
            var content = File.ReadAllText(file);
            var titleMatch = PublishTitleRegex.Match(content);
            string? title = null;

            if (titleMatch.Success)
            {
                title = titleMatch.Groups[1].Value
                                  .Replace("\\\"", "\"", StringComparison.Ordinal)
                                  .Replace("\\\\", "\\", StringComparison.Ordinal)
                                  .Trim();
                if (title.Length == 0)
                {
                    title = null;
                }
            }

            long unix = 0;
            var unixMatch = PublishTimeUnixRegex.Match(content);
            if (unixMatch.Success)
            {
                long.TryParse(unixMatch.Groups[1].Value, out unix);
            }

            var readable = string.Empty;
            var readableMatch = PublishTimeReadableRegex.Match(content);
            if (readableMatch.Success)
            {
                readable = readableMatch.Groups[1].Value.Trim();
            }

            return (title, unix, readable);
        }
        catch
        {
            return (null, 0, string.Empty);
        }
    }

    /// <summary>
    /// Finds a single loadable VPK directly inside a folder (returns null if none or ambiguous).
    /// </summary>
    public static string? FindDirectMapVpk(string folderPath)
    {
        if (!Directory.Exists(folderPath))
        {
            return null;
        }

        var folder = Path.GetFileName(Path.GetFullPath(folderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var dirVpk = Path.Combine(folderPath, folder + "_dir.vpk");

        if (File.Exists(dirVpk))
        {
            return dirVpk;
        }

        var dirCandidates = Directory.GetFiles(folderPath, "*_dir.vpk");
        if (dirCandidates.Length == 1)
        {
            return dirCandidates[0];
        }

        var candidates = Directory.GetFiles(folderPath, "*.vpk")
                                  .Where(f => !VolumeVpkRegex.IsMatch(Path.GetFileName(f)))
                                  .ToArray();

        return candidates.Length == 1 ? candidates[0] : null;
    }

    /// <summary>
    /// Scans all immediate subdirectories of a workshop/parent folder and returns discovered maps
    /// with their display names read from each subfolder's publish_data.txt ("title").
    /// </summary>
    public static List<WorkshopMapInfo> ScanWorkshopFolder(string rootFolder)
    {
        var results = new List<WorkshopMapInfo>();
        if (!Directory.Exists(rootFolder))
        {
            return results;
        }

        string[] subdirs;
        try
        {
            subdirs = Directory.GetDirectories(rootFolder);
        }
        catch
        {
            return results;
        }

        foreach (var dir in subdirs)
        {
            try
            {
                var vpk = FindDirectMapVpk(dir);
                if (vpk is null)
                {
                    continue;
                }

                var folderName = Path.GetFileName(dir);
                var (title, unix, readable) = ReadPublishData(dir);

                if (unix == 0)
                {
                    unix = new DateTimeOffset(File.GetLastWriteTimeUtc(vpk)).ToUnixTimeSeconds();
                }

                if (string.IsNullOrWhiteSpace(readable))
                {
                    readable = File.GetLastWriteTime(vpk).ToString("yyyy-MM-dd HH:mm");
                }

                results.Add(new WorkshopMapInfo
                {
                    FolderPath = dir,
                    FolderName = folderName,
                    VpkPath = vpk,
                    Title = title ?? Path.GetFileNameWithoutExtension(vpk),
                    HasPublishTitle = title is not null,
                    PublishTimeUnix = unix,
                    PublishTimeText = readable,
                });
            }
            catch
            {
                // skip unreadable subdirectories
            }
        }

        return results.OrderByDescending(x => x.PublishTimeUnix)
                      .ThenBy(x => x.Title, StringComparer.OrdinalIgnoreCase)
                      .ToList();
    }

    /// <summary>
    /// Resolves a user-dropped path (a folder, a *_dir.vpk, a split volume *_000.vpk, or a jsonc file).
    /// Returns the resolved file path and an optional hint message.
    /// </summary>
    public static (string? ResolvedPath, string? Warning, bool IsVpk) ResolveInputPath(string inputPath)
    {
        var full = Path.GetFullPath(inputPath);

        if (Directory.Exists(full))
        {
            var folder = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var dirVpk = Path.Combine(full, folder + "_dir.vpk");

            if (File.Exists(dirVpk))
            {
                return (dirVpk, $"已从文件夹自动定位目录包: {Path.GetFileName(dirVpk)}", true);
            }

            var dirCandidates = Directory.GetFiles(full, "*_dir.vpk");

            if (dirCandidates.Length == 1)
            {
                return (dirCandidates[0], $"已从文件夹自动定位目录包: {Path.GetFileName(dirCandidates[0])}", true);
            }

            var candidates = Directory.GetFiles(full, "*.vpk")
                                      .Where(f => !VolumeVpkRegex.IsMatch(Path.GetFileName(f)))
                                      .ToArray();

            if (candidates.Length == 1)
            {
                return (candidates[0], $"已从文件夹自动定位 VPK: {Path.GetFileName(candidates[0])}", true);
            }

            return (null, $"文件夹中未找到唯一的 *_dir.vpk: {full}", false);
        }

        if (!File.Exists(full))
        {
            return (null, $"文件不存在: {full}", false);
        }

        var fileName = Path.GetFileName(full);

        if (VolumeVpkRegex.IsMatch(fileName))
        {
            var prefix = VolumeVpkRegex.Replace(fileName, string.Empty);
            var siblingDir = Path.Combine(Path.GetDirectoryName(full)!, prefix + "_dir.vpk");

            if (File.Exists(siblingDir))
            {
                return (siblingDir, $"检测到分卷文件 {fileName}，已自动切换到目录包 {Path.GetFileName(siblingDir)}", true);
            }

            return (null, $"检测到分卷 VPK ({fileName})，请拖入对应的 *_dir.vpk 或所在文件夹。", false);
        }

        if (IsVpkFile(full))
        {
            return (full, null, true);
        }

        return (full, null, false);
    }

    public static bool IsVpkFile(string path)
    {
        if (path.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> signature = stackalloc byte[4];
            return stream.Read(signature) == 4
                   && signature[0] == 0x34 && signature[1] == 0x12 && signature[2] == 0xAA && signature[3] == 0x55;
        }
        catch
        {
            return false;
        }
    }

    public static MapExtraction Extract(string path, Action<string>? log = null)
    {
        using var package = new Package();
        package.Read(path);

        var maps = new List<(string Name, List<KeyValuePair<string, string>> Entries)>();

        foreach (var (ext, entries) in package.Entries ?? [])
        {
            if (!ext.Equals("vpk", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var entry in entries)
            {
                log?.Invoke($"读取地图包: {entry.FileName} ...");
                package.ReadEntry(entry, out var bin);
                maps.Add((entry.FileName, ParseMapVpk(bin, log)));
            }
        }

        if (maps.Count == 0)
        {
            return new MapExtraction
            {
                PrimaryName = Path.GetFileNameWithoutExtension(path),
                Sources = 0,
                MapNames = [],
                Entries = [],
            };
        }

        var ordered = maps.OrderByDescending(x => !x.Name.EndsWith("_skybox", StringComparison.OrdinalIgnoreCase))
                          .ThenByDescending(x => x.Entries.Count)
                          .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                          .ToList();

        var merged = new List<KeyValuePair<string, string>>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, entries) in ordered)
        {
            var added = 0;

            foreach (var (key, value) in entries)
            {
                if (seen.Add(key))
                {
                    merged.Add(new KeyValuePair<string, string>(key, value));
                    added++;
                }
            }

            log?.Invoke($"  -> {name}: +{added} 条 (累计 {merged.Count})");
        }

        return new MapExtraction
        {
            PrimaryName = ordered[0].Name,
            Sources = maps.Count,
            MapNames = ordered.Select(x => x.Name).ToList(),
            Entries = merged,
        };
    }

    private static List<KeyValuePair<string, string>> ParseMapVpk(byte[] bin, Action<string>? log)
    {
        using var memory = new MemoryStream(bin);
        using var vpk = new Package();
        vpk.SetFileName("map.vpk");
        vpk.Read(memory);

        var result = new List<KeyValuePair<string, string>>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (ext, entries) in vpk.Entries ?? [])
        {
            if (!ext.Equals("vents_c", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var vent in entries)
            {
                try
                {
                    vpk.ReadEntry(vent, out var ventBytes);

                    using var stream = new MemoryStream(ventBytes);
                    using var resource = new Resource();
                    resource.FileName = $"{vent.FileName}.{vent.TypeName}";
                    resource.Read(stream);

                    if (resource.DataBlock is not EntityLump lump)
                    {
                        continue;
                    }

                    foreach (var entity in lump.GetEntities())
                    {
                        if (entity.Connections is null)
                        {
                            continue;
                        }

                        foreach (var connection in entity.Connections)
                        {
                            var param = connection.OverrideParam;

                            if (param is null || !param.Contains("say", StringComparison.Ordinal))
                            {
                                continue;
                            }

                            var text = param.Replace("say ", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();

                            if (seen.Add(text))
                            {
                                result.Add(new KeyValuePair<string, string>(text, text));
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    log?.Invoke($"! 无法解析实体块 {vent.GetFullPath()}: {e.Message}");
                }
            }
        }

        return result;
    }
}
