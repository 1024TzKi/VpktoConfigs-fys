using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace VpkToConfigs.Core;

/// <summary>Writes and updates per-map files and JSON entries directly in a cs2/2001 repository.</summary>
internal static class RepoWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Regex CfgVarLineRegex = new(@"^([a-zA-Z0-9_]+)\s+""([^""]*)""\s*$", RegexOptions.Compiled);

    public static bool IsValid(string? repo)
        => !string.IsNullOrWhiteSpace(repo)
           && Directory.Exists(Path.Combine(repo, "sharp", "configs"))
           && Directory.Exists(Path.Combine(repo, "csgo", "cfg", "map-configs"));

    public static bool IsExistingMap(string repo, string map)
    {
        if (!IsValid(repo) || !PathSafety.TryValidateMapName(map, out var safeMap))
        {
            return false;
        }

        return File.Exists(PathSafety.EnsureInsideRoot(repo, Path.Combine(repo, "csgo", "cfg", "map-configs", safeMap + ".cfg"), safeMap))
               || File.Exists(PathSafety.EnsureInsideRoot(repo, Path.Combine(repo, "sharp", "configs", "rewards", safeMap + ".jsonc"), safeMap))
               || File.Exists(PathSafety.EnsureInsideRoot(repo, Path.Combine(repo, "sharp", "configs", "translations", safeMap + ".jsonc"), safeMap))
               || HasJsonKey(Path.Combine(repo, "sharp", "configs", "maps.json"), safeMap);
    }

    public static List<TargetFilePreview> Preview(string repo, string map, long[] authors, WriteSelection? selection = null)
    {
        selection ??= new WriteSelection();
        var list = new List<TargetFilePreview>();

        if (!IsValid(repo) || !PathSafety.TryValidateMapName(map, out var safeMap))
        {
            return list;
        }

        map = safeMap;

        var existingMap = IsExistingMap(repo, map);

        void AddFile(string label, string rel, bool enabled)
        {
            if (!enabled)
            {
                return;
            }

            var full = Path.Combine(repo, rel);
            var exists = File.Exists(full);
            list.Add(new TargetFilePreview
            {
                Label = label,
                RelativePath = rel,
                ActionText = exists ? "已存在 → 直接更新" : "新增文件",
                WillBackup = false,
                WillSkip = false,
            });
        }

        AddFile("地图参数 (CFG)", Path.Combine("csgo", "cfg", "map-configs", map + ".cfg"), selection.WriteCfg);
        AddFile("奖励配置 (Rewards)", Path.Combine("sharp", "configs", "rewards", map + ".jsonc"), selection.WriteRewards);
        AddFile("文本翻译 (Translations)", Path.Combine("sharp", "configs", "translations", map + ".jsonc"), selection.WriteTranslations);

        if (selection.WriteBosses)
        {
            var bossRel = Path.Combine("sharp", "configs", "bosses", map + ".jsonc");
            var bossExists = File.Exists(Path.Combine(repo, bossRel));
            list.Add(new TargetFilePreview
            {
                Label = "Boss 血条 (Bosses)",
                RelativePath = bossRel,
                ActionText = bossExists
                    ? "已存在 → 保留原文件"
                    : existingMap ? "已有地图无 Boss → 跳过" : "新增文件",
                WillBackup = false,
                WillSkip = bossExists || existingMap,
            });
        }

        if (selection.WriteMapsJson)
        {
            var mapsPath = Path.Combine(repo, "sharp", "configs", "maps.json");
            var hasKey = HasJsonKey(mapsPath, map);
            list.Add(new TargetFilePreview
            {
                Label = "预定参数 (maps.json)",
                RelativePath = Path.Combine("sharp", "configs", "maps.json"),
                ActionText = hasKey ? "已存在条目 → 直接更新" : "按字母序插入条目",
                WillBackup = false,
                WillSkip = false,
            });
        }

        if (selection.WriteMappersJson)
        {
            var mappersPath = Path.Combine(repo, "sharp", "configs", "mappers.json");
            if (authors.Length == 0)
            {
                list.Add(new TargetFilePreview
                {
                    Label = "作者列表 (mappers.json)",
                    RelativePath = Path.Combine("sharp", "configs", "mappers.json"),
                    ActionText = "未填作者64位id → 跳过",
                    WillBackup = false,
                    WillSkip = true,
                });
            }
            else
            {
                var hasKey = HasJsonKey(mappersPath, map);
                list.Add(new TargetFilePreview
                {
                    Label = "作者列表 (mappers.json)",
                    RelativePath = Path.Combine("sharp", "configs", "mappers.json"),
                    ActionText = hasKey ? $"已存在条目 → 直接更新 ({authors.Length} 位作者)" : $"按字母序插入 ({authors.Length} 位作者)",
                    WillBackup = false,
                    WillSkip = false,
                });
            }
        }

        return list;
    }

    private static bool HasJsonKey(string path, string key)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(key, out _);
        }
        catch
        {
            return false;
        }
    }

    public static void Write(
        string repo,
        string map,
        JsonObject translations,
        string header,
        long[] authors,
        MapsEntryDefaults? mapsDefaults = null,
        RewardDefaults? rewardDefaults = null,
        WriteSelection? selection = null,
        Action<string>? log = null,
        IReadOnlyList<RewardStageRow>? rewardStages = null,
        IReadOnlyDictionary<string, string>? cfgOverrides = null,
        string? existingCfgTemplate = null,
        string? existingRewardsHeader = null,
        BossConfigData? bossData = null,
        string? existingBossesHeader = null,
        bool forceWriteBosses = false)
    {
        selection ??= new WriteSelection();
        mapsDefaults ??= new MapsEntryDefaults();
        rewardDefaults ??= new RewardDefaults();
        map = PathSafety.ValidateMapName(map);

        var isExistingMapBeforeWrite = IsExistingMap(repo, map);

        var cfgPath = PathSafety.EnsureInsideRoot(repo, Path.Combine(repo, "csgo", "cfg", "map-configs", map + ".cfg"), map + ".cfg");
        var rewardPath = PathSafety.EnsureInsideRoot(repo, Path.Combine(repo, "sharp", "configs", "rewards", map + ".jsonc"), map + ".jsonc");
        var translationPath = PathSafety.EnsureInsideRoot(repo, Path.Combine(repo, "sharp", "configs", "translations", map + ".jsonc"), map + ".jsonc");
        var bossPath = PathSafety.EnsureInsideRoot(repo, Path.Combine(repo, "sharp", "configs", "bosses", map + ".jsonc"), map + ".jsonc");
        var mapsPath = PathSafety.EnsureInsideRoot(repo, Path.Combine(repo, "sharp", "configs", "maps.json"), "maps.json");
        var mappersPath = PathSafety.EnsureInsideRoot(repo, Path.Combine(repo, "sharp", "configs", "mappers.json"), "mappers.json");

        if (selection.WriteCfg)
        {
            WriteFileInPlace(repo, cfgPath, BuildCfg(map, cfgOverrides, existingCfgTemplate), log);
        }

        if (selection.WriteRewards)
        {
            var rewardsContent = rewardStages is { Count: > 0 }
                ? BuildRewards(rewardStages, existingRewardsHeader)
                : BuildRewards(rewardDefaults);
            WriteFileInPlace(repo, rewardPath, rewardsContent, log);
        }

        if (selection.WriteTranslations)
        {
            WriteFileInPlace(repo, translationPath, header + translations.ToJsonString(JsonOptions) + "\n", log);
        }

        if (selection.WriteBosses)
        {
            if (forceWriteBosses && bossData is not null)
            {
                WriteFileInPlace(repo, bossPath, BuildBosses(bossData, existingBossesHeader), log);
            }
            else if (File.Exists(bossPath))
            {
                var rel = Path.GetRelativePath(repo, bossPath);
                log?.Invoke($"  - 已存在 {rel}，保留原 Boss 配置");
            }
            else if (isExistingMapBeforeWrite)
            {
                var rel = Path.GetRelativePath(repo, bossPath);
                log?.Invoke($"  - 已有地图原本不存在 {rel}，跳过自动生成");
            }
            else
            {
                var content = bossData is { HasAnyContent: true }
                    ? BuildBosses(bossData, existingBossesHeader)
                    : BuildBosses();
                WriteFileInPlace(repo, bossPath, content, log);
            }
        }

        if (selection.WriteMapsJson)
        {
            UpsertMapsEntry(mapsPath, map, mapsDefaults, log);
        }

        if (selection.WriteMappersJson)
        {
            if (authors.Length > 0)
            {
                UpsertMapperEntry(mappersPath, map, authors, log);
            }
            else
            {
                log?.Invoke("  - 没有作者64位id，跳过 mappers.json");
            }
        }
    }

    private static void WriteFileInPlace(string repo, string path, string content, Action<string>? log)
    {
        var safePath = PathSafety.EnsureInsideRoot(repo, path, path);
        var relative = Path.GetRelativePath(repo, safePath);
        var existed = File.Exists(safePath);
        Directory.CreateDirectory(Path.GetDirectoryName(safePath)!);
        File.WriteAllText(safePath, Normalize(content), new UTF8Encoding(false));
        log?.Invoke(existed ? $"  √ 更新 {relative}" : $"  √ 新增 {relative}");
    }

    private static void UpsertMapsEntry(string path, string map, MapsEntryDefaults defaults, Action<string>? log)
    {
        if (!File.Exists(path))
        {
            log?.Invoke($"  ! 找不到 {path}，跳过 maps.json");
            return;
        }

        var text = File.ReadAllText(path);
        bool exists;

        using (var doc = JsonDocument.Parse(text))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("maps.json 不是 JSON 对象");
            }

            exists = doc.RootElement.TryGetProperty(map, out var existingEl);
            if (exists && MapsEntryEquals(existingEl, defaults))
            {
                log?.Invoke($"  - maps.json 中 {map} 参数未变化，跳过");
                return;
            }
        }

        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        var closeIndex = lines.FindLastIndex(line => line.TrimEnd() == "}");

        if (closeIndex < 0)
        {
            throw new InvalidDataException("maps.json 结尾异常");
        }

        var entry = BuildMapsEntry(map, defaults).Replace("\r\n", "\n").Split('\n').ToList();

        if (exists)
        {
            var keyPrefix = $"  \"{map}\": ";
            var start = lines.FindIndex(0, closeIndex, l => l.StartsWith(keyPrefix, StringComparison.Ordinal));
            if (start < 0)
            {
                throw new InvalidDataException($"在 maps.json 中无法定位现有条目 {map}");
            }

            var end = start;
            while (end < closeIndex && !Regex.IsMatch(lines[end], @"^  \},?\s*$"))
            {
                end++;
            }

            if (end >= closeIndex)
            {
                throw new InvalidDataException($"maps.json 中条目 {map} 格式异常");
            }

            if (lines[end].TrimEnd().EndsWith(','))
            {
                entry[^1] += ",";
            }

            lines.RemoveRange(start, end - start + 1);
            lines.InsertRange(start, entry);

            var updated = string.Join('\n', lines);
            using var verify = JsonDocument.Parse(updated);
            File.WriteAllText(path, updated, new UTF8Encoding(false));
            log?.Invoke($"  √ maps.json 已直接更新 {map}");
            return;
        }

        var keys = new List<(int Index, string Key)>();

        for (var i = 0; i < closeIndex; i++)
        {
            var match = Regex.Match(lines[i], "^  \"([^\"]+)\": ");

            if (match.Success)
            {
                keys.Add((i, match.Groups[1].Value));
            }
        }

        var insertAt = keys.FindIndex(k => string.Compare(k.Key, map, StringComparison.OrdinalIgnoreCase) > 0);

        if (insertAt >= 0)
        {
            entry[^1] += ",";
            lines.InsertRange(keys[insertAt].Index, entry);
        }
        else
        {
            if (keys.Count > 0)
            {
                var close = keys[^1].Index + 1;

                while (close < closeIndex && !lines[close].TrimStart().StartsWith('}'))
                {
                    close++;
                }

                if (!lines[close].TrimEnd().EndsWith(','))
                {
                    lines[close] = lines[close].TrimEnd() + ",";
                }
            }

            lines.InsertRange(closeIndex, entry);
        }

        var resultText = string.Join('\n', lines);
        using var verifyInsert = JsonDocument.Parse(resultText);
        File.WriteAllText(path, resultText, new UTF8Encoding(false));
        log?.Invoke($"  √ maps.json 已按字母序插入 {map}");
    }

    private static void UpsertMapperEntry(string path, string map, long[] authors, Action<string>? log)
    {
        if (!File.Exists(path))
        {
            log?.Invoke($"  ! 找不到 {path}，跳过 mappers.json");
            return;
        }

        var text = File.ReadAllText(path);
        bool exists;

        using (var doc = JsonDocument.Parse(text))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("mappers.json 不是 JSON 对象");
            }

            exists = doc.RootElement.TryGetProperty(map, out var existingEl);
            if (exists && MapperAuthorsEquals(existingEl, authors))
            {
                log?.Invoke($"  - mappers.json 中 {map} 作者列表未变化，跳过");
                return;
            }
        }

        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        var closeIndex = lines.FindLastIndex(line => line.TrimEnd() == "}");

        if (closeIndex < 0)
        {
            throw new InvalidDataException("mappers.json 结尾异常");
        }

        var entry = $"  \"{map}\": [{string.Join(", ", authors.Select(x => x.ToString(CultureInfo.InvariantCulture)))}]";

        if (exists)
        {
            var keyPrefix = $"  \"{map}\": ";
            var start = lines.FindIndex(0, closeIndex, l => l.StartsWith(keyPrefix, StringComparison.Ordinal));
            if (start < 0)
            {
                throw new InvalidDataException($"在 mappers.json 中无法定位现有条目 {map}");
            }

            var end = start;
            while (end < closeIndex && !lines[end].TrimEnd().EndsWith(']') && !lines[end].TrimEnd().EndsWith("],", StringComparison.Ordinal))
            {
                end++;
            }

            var hadComma = lines[end].TrimEnd().EndsWith(',');
            lines.RemoveRange(start, end - start + 1);
            lines.Insert(start, hadComma ? entry + "," : entry);

            var updated = string.Join('\n', lines);
            using var verify = JsonDocument.Parse(updated);
            File.WriteAllText(path, updated, new UTF8Encoding(false));
            log?.Invoke($"  √ mappers.json 已直接更新 {map}");
            return;
        }

        var keys = new List<(int Index, string Key)>();

        for (var i = 0; i < closeIndex; i++)
        {
            var match = Regex.Match(lines[i], "^  \"([^\"]+)\": ");

            if (match.Success)
            {
                keys.Add((i, match.Groups[1].Value));
            }
        }

        var insertAt = keys.FindIndex(k => string.Compare(k.Key, map, StringComparison.OrdinalIgnoreCase) > 0);

        if (insertAt >= 0)
        {
            lines.Insert(keys[insertAt].Index, entry + ",");
        }
        else
        {
            if (keys.Count > 0)
            {
                var last = keys[^1].Index;

                if (!lines[last].TrimEnd().EndsWith(','))
                {
                    lines[last] = lines[last].TrimEnd() + ",";
                }
            }

            lines.Insert(closeIndex, entry);
        }

        var resultText = string.Join('\n', lines);
        using var verifyInsert = JsonDocument.Parse(resultText);
        File.WriteAllText(path, resultText, new UTF8Encoding(false));
        log?.Invoke($"  √ mappers.json 已按字母序插入 {map}");
    }

    private static string ReadCfgTemplate()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("VpkToConfigs.map-config.cfg")
                           ?? throw new InvalidOperationException("内置 cfg 模版缺失");
        using var reader = new StreamReader(stream, Encoding.UTF8);

        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    public static List<MapCfgItem> LoadCfgItems(
        IReadOnlyDictionary<string, string>? overrides = null,
        bool useOverridesAsBaseline = true,
        bool isExistingRepoBaseline = false)
    {
        var lines = ReadCfgTemplate().Split('\n');
        var items = new List<MapCfgItem>();

        var category = "Global";
        var desc = string.Empty;
        var min = string.Empty;
        var max = string.Empty;
        var type = string.Empty;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();

            if (line.StartsWith("///", StringComparison.Ordinal) && !line.StartsWith("////", StringComparison.Ordinal))
            {
                var heading = line.TrimStart('/').Trim();
                if (!string.IsNullOrWhiteSpace(heading) && !heading.Equals("ConVars", StringComparison.OrdinalIgnoreCase))
                {
                    category = heading;
                }

                continue;
            }

            if (line.StartsWith("// 说  明:", StringComparison.Ordinal))
            {
                desc = line["// 说  明:".Length..].Trim();
                continue;
            }

            if (line.StartsWith("// 最小值:", StringComparison.Ordinal))
            {
                min = line["// 最小值:".Length..].Trim();
                continue;
            }

            if (line.StartsWith("// 最大值:", StringComparison.Ordinal))
            {
                max = line["// 最大值:".Length..].Trim();
                continue;
            }

            if (line.StartsWith("// 类  型:", StringComparison.Ordinal))
            {
                type = line["// 类  型:".Length..].Trim();
                continue;
            }

            var match = CfgVarLineRegex.Match(line);
            if (match.Success)
            {
                var name = match.Groups[1].Value;
                var defVal = match.Groups[2].Value;
                var val = overrides is not null && overrides.TryGetValue(name, out var ov) && !string.IsNullOrWhiteSpace(ov)
                    ? ov.Trim()
                    : defVal;
                var baseline = useOverridesAsBaseline ? val : defVal;

                items.Add(new MapCfgItem(val)
                {
                    Category = category,
                    Name = name,
                    Description = desc,
                    Min = min,
                    Max = max,
                    ValueType = type,
                    DefaultValue = defVal,
                    BaselineValue = baseline,
                    HasExistingBaseline = isExistingRepoBaseline,
                });

                desc = string.Empty;
                min = string.Empty;
                max = string.Empty;
                type = string.Empty;
            }
        }

        return items;
    }

    public static string BuildCfg(string map, IReadOnlyDictionary<string, string>? overrides = null, string? existingTemplate = null)
    {
        var template = !string.IsNullOrWhiteSpace(existingTemplate)
            ? existingTemplate.Replace("\r\n", "\n")
            : ReadCfgTemplate().Replace("{{MAP}}", map);

        if (overrides is null || overrides.Count == 0)
        {
            return template;
        }

        var lines = template.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var match = CfgVarLineRegex.Match(lines[i].Trim());
            if (match.Success)
            {
                var name = match.Groups[1].Value;
                if (overrides.TryGetValue(name, out var val) && !string.IsNullOrWhiteSpace(val))
                {
                    lines[i] = $"{name} \"{val.Trim().Replace("\"", string.Empty)}\"";
                }
            }
        }

        return string.Join('\n', lines);
    }

    public static string BuildRewards(RewardDefaults defaults)
    {
        var count = Math.Clamp(defaults.StageCount, 1, 50);
        var stages = Enumerable.Range(1, count)
                               .Select(i => RewardStageRow.FromDefaults(i, defaults))
                               .ToList();
        return BuildRewards(stages);
    }

    public static string BuildRewards(IReadOnlyList<RewardStageRow> stages, string? existingHeader = null)
    {
        var header = !string.IsNullOrWhiteSpace(existingHeader)
            ? existingHeader.Replace("\r\n", "\n").TrimEnd('\n') + "\n\n"
            : string.Join('\n', new[]
            {
                "// Round Reward configuration file generator.",
                "// Reward Version v22",
                "// Copyright 2026 Kyle 'Kxnrl' Frankiss.",
                "// https://github.com/Kxnrl",
                "",
                "  // 可用字段:",
                "  // rankPasses (int)   -> 通关云点",
                "  // rankDamage (int)   -> 伤害结算云点比例",
                "  // rankIntern (float) -> 低保云点比例 (每分钟)",
                "  // econPasses (int)   -> 通关龙晶",
                "  // econDamage (int)   -> 伤害结算龙晶比例",
                "  // econIntern (float) -> 低保龙晶比例 (每分钟)",
                "",
            }) + "\n";

        var body = new JsonObject();

        for (var i = 0; i < stages.Count; i++)
        {
            var row = stages[i];
            var key = (i + 1).ToString(CultureInfo.InvariantCulture);
            body[key] = new JsonObject
            {
                ["rankPasses"] = row.RankPasses,
                ["rankDamage"] = row.RankDamage,
                ["rankIntern"] = row.RankIntern,
                ["econPasses"] = row.EconPasses,
                ["econDamage"] = row.EconDamage,
                ["econIntern"] = row.EconIntern,
            };
        }

        return header + body.ToJsonString(JsonOptions) + "\n";
    }

    private static string DefaultBossesHeader() => string.Join('\n', new[]
    {
        "// BossHP configuration file generator.",
        "// Boss Version v23",
        "// Copyright 2026 Kyle 'Kxnrl' Frankiss.",
        "// https://github.com/Kxnrl",
        "",
        "  // 可用字段:",
        "  // [Boss (Breakables/Counters)]",
        "  // display    (string)   -> 显示的名称",
        "  // hitbox     (string)   -> 打击框",
        "  // stages     (int)      -> 阶段数",
        "  // target     (string)   -> 目标名称 (Breakable only)",
        "  // count      (int)      -> 血条格数 (Breakable only)",
        "  // iterator   (string)   -> 计数器 (MathCounter only)",
        "  // backup     (string)   -> 后备计数器 (MathCounter only)",
        "  // mass       (int)      -> 后备算法参数 (MathCounter only)",
        "  // counter    (string)   -> 血条计数器 (MathCounter only)",
        "  // increase   (bool)     -> iterator是OnHitMax模式 (MathCounter only)",
        "  // reverse    (bool)     -> counter是OnHitMax模式 (MathCounter only)",
        "  // [Npc (Monsters)]",
        "  // display    (string)   -> 显示的名称",
        "  // identity   (string)   -> UniqueHammerId (同时支持Counter/Breakable)",
        "",
    }) + "\n";

    public static string BuildBosses()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("VpkToConfigs.bosses.jsonc")
                           ?? throw new InvalidOperationException("内置 bosses 模版缺失");
        using var reader = new StreamReader(stream, Encoding.UTF8);

        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    public static string BuildBosses(BossConfigData data, string? existingHeader = null)
    {
        var header = !string.IsNullOrWhiteSpace(existingHeader)
            ? existingHeader.Replace("\r\n", "\n").TrimEnd('\n') + "\n\n"
            : DefaultBossesHeader();

        var root = new JsonObject();

        if (data.Proxy)
        {
            root["Proxy"] = true;
        }

        if (data.Counters.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var c in data.Counters)
            {
                var obj = new JsonObject();
                if (!string.IsNullOrWhiteSpace(c.Iterator)) obj["iterator"] = c.Iterator.Trim();
                if (!string.IsNullOrWhiteSpace(c.Backup)) obj["backup"] = c.Backup.Trim();
                if (int.TryParse(c.Mass.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mass)) obj["mass"] = mass;
                if (!string.IsNullOrWhiteSpace(c.Counter)) obj["counter"] = c.Counter.Trim();
                if (!string.IsNullOrWhiteSpace(c.Hitbox)) obj["hitbox"] = c.Hitbox.Trim();
                if (int.TryParse(c.Stages.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var stages)) obj["stages"] = stages;
                if (c.Increase) obj["increase"] = true;
                if (c.Reverse) obj["reverse"] = true;
                if (!string.IsNullOrWhiteSpace(c.Display)) obj["display"] = c.Display.Trim();
                arr.Add(obj);
            }

            root["Counters"] = arr;
        }

        if (data.Breakables.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var b in data.Breakables)
            {
                var obj = new JsonObject();
                if (!string.IsNullOrWhiteSpace(b.Target)) obj["target"] = b.Target.Trim();
                if (!string.IsNullOrWhiteSpace(b.Hitbox)) obj["hitbox"] = b.Hitbox.Trim();
                if (int.TryParse(b.Count.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cnt)) obj["count"] = cnt;
                if (int.TryParse(b.Stages.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var stages)) obj["stages"] = stages;
                if (!string.IsNullOrWhiteSpace(b.Display)) obj["display"] = b.Display.Trim();
                arr.Add(obj);
            }

            root["Breakables"] = arr;
        }

        if (data.Monsters.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var m in data.Monsters)
            {
                var obj = new JsonObject();
                if (!string.IsNullOrWhiteSpace(m.Identity)) obj["identity"] = m.Identity.Trim();
                if (!string.IsNullOrWhiteSpace(m.Display)) obj["display"] = m.Display.Trim();
                arr.Add(obj);
            }

            root["Monsters"] = arr;
        }

        return header + root.ToJsonString(JsonOptions) + "\n";
    }

    public static string BuildMapsEntry(string map, MapsEntryDefaults defaults)
    {
        var encodedMap = JsonSerializer.Serialize(map, JsonOptions);
        var times = string.Join(", ", defaults.ParseCertainTimes().Select(x => x.ToString(CultureInfo.InvariantCulture)));
        return string.Join('\n', new[]
        {
            $"  {encodedMap}: {{",
            $"    \"admin\": {(defaults.Admin ? "true" : "false")},",
            $"    \"certainTimes\": [{times}],",
            $"    \"cooldown\": {defaults.Cooldown.ToString(CultureInfo.InvariantCulture)},",
            $"    \"nomination\": {(defaults.Nomination ? "true" : "false")},",
            $"    \"price\": {defaults.Price.ToString(CultureInfo.InvariantCulture)},",
            $"    \"requiredOnline\": {defaults.RequiredOnline.ToString(CultureInfo.InvariantCulture)},",
            $"    \"requiredPlayers\": {defaults.RequiredPlayers.ToString(CultureInfo.InvariantCulture)}",
            "  }",
        });
    }

    private static bool MapperAuthorsEquals(JsonElement existingEl, long[] authors)
    {
        if (existingEl.ValueKind != JsonValueKind.Array || existingEl.GetArrayLength() != authors.Length)
        {
            return false;
        }

        var idx = 0;
        foreach (var item in existingEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out var val) || val != authors[idx])
            {
                return false;
            }

            idx++;
        }

        return true;
    }

    private static bool MapsEntryEquals(JsonElement existingEl, MapsEntryDefaults defaults)
    {
        if (existingEl.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!existingEl.TryGetProperty("admin", out var adminEl) || adminEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || adminEl.GetBoolean() != defaults.Admin)
        {
            return false;
        }

        if (!existingEl.TryGetProperty("nomination", out var nomEl) || nomEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || nomEl.GetBoolean() != defaults.Nomination)
        {
            return false;
        }

        if (!existingEl.TryGetProperty("cooldown", out var cdEl) || !cdEl.TryGetInt32(out var cd) || cd != defaults.Cooldown)
        {
            return false;
        }

        if (!existingEl.TryGetProperty("price", out var priceEl) || !priceEl.TryGetInt32(out var price) || price != defaults.Price)
        {
            return false;
        }

        if (!existingEl.TryGetProperty("requiredOnline", out var onlineEl) || !onlineEl.TryGetInt32(out var online) || online != defaults.RequiredOnline)
        {
            return false;
        }

        if (!existingEl.TryGetProperty("requiredPlayers", out var playersEl) || !playersEl.TryGetInt32(out var players) || players != defaults.RequiredPlayers)
        {
            return false;
        }

        var targetTimes = defaults.ParseCertainTimes();
        if (!existingEl.TryGetProperty("certainTimes", out var timesEl) || timesEl.ValueKind != JsonValueKind.Array || timesEl.GetArrayLength() != targetTimes.Length)
        {
            return false;
        }

        var idx = 0;
        foreach (var item in timesEl.EnumerateArray())
        {
            if (!item.TryGetInt32(out var t) || t != targetTimes[idx])
            {
                return false;
            }

            idx++;
        }

        return true;
    }

    public static string BuildEntWatch(IReadOnlyList<EntWatchItemRow> items, string? existingHeader = null)
        => EntWatchExtractor.BuildJsonc(items, existingHeader);

    public static string GetEntWatchDesktopPath(string? map)
    {
        var stem = string.IsNullOrWhiteSpace(map)
            ? "entwatch"
            : PathSafety.SanitizeSingleSegment(map.Trim().ToLowerInvariant(), "entwatch");
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        return PathSafety.EnsureInsideRoot(desktop, Path.Combine(desktop, stem + ".jsonc"), stem + ".jsonc");
    }

    public static string WriteEntWatchToDesktop(string? map, IReadOnlyList<EntWatchItemRow> items, string? existingHeader = null, Action<string>? log = null)
    {
        var path = GetEntWatchDesktopPath(map);
        var existed = File.Exists(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Normalize(BuildEntWatch(items, existingHeader)), new UTF8Encoding(false));
        log?.Invoke(existed ? $"  √ 更新桌面 EntWatch 配置: {path}" : $"  √ 生成 EntWatch 配置到桌面: {path}");
        return path;
    }

    private static string Normalize(string content) => content.Replace("\r\n", "\n");
}
