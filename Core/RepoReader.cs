using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace VpkToConfigs.Core;

internal sealed class ExistingMapConfigs
{
    public string? CfgPath { get; init; }
    public string? CfgText { get; init; }
    public Dictionary<string, string> CfgValues { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public string? RewardsPath { get; init; }
    public string? RewardsHeader { get; init; }
    public List<RewardStageRow>? RewardStages { get; init; }

    public string? TranslationsPath { get; init; }
    public string? TranslationsHeader { get; init; }
    public JsonObject? TranslationsRoot { get; init; }

    public string? BossesPath { get; init; }
    public string? BossesHeader { get; init; }
    public BossConfigData? BossesData { get; init; }

    public string? EntWatchPath { get; init; }
    public string? EntWatchHeader { get; init; }
    public List<EntWatchItemRow>? EntWatchItems { get; init; }

    public MapsEntryDefaults? MapsEntry { get; init; }
    public long[]? Authors { get; init; }
    public bool HasBosses => BossesPath is not null;
    public bool HasEntWatch => EntWatchPath is not null;

    public bool HasAny => CfgText is not null
                          || RewardStages is not null
                          || TranslationsRoot is not null
                          || MapsEntry is not null
                          || Authors is not null
                          || HasBosses;
}

internal static class RepoReader
{
    private static readonly Regex CfgVarLineRegex = new(@"^([a-zA-Z0-9_]+)\s+""([^""]*)""", RegexOptions.Compiled);

    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static ExistingMapConfigs Load(string? repo, string? map)
    {
        if (!RepoWriter.IsValid(repo) || !PathSafety.TryValidateMapName(map, out var safeMap))
        {
            return new ExistingMapConfigs();
        }

        map = safeMap;
        var cfgPath = PathSafety.EnsureInsideRoot(repo!, Path.Combine(repo!, "csgo", "cfg", "map-configs", map + ".cfg"), map + ".cfg");
        var rewardPath = PathSafety.EnsureInsideRoot(repo!, Path.Combine(repo!, "sharp", "configs", "rewards", map + ".jsonc"), map + ".jsonc");
        var translationPath = PathSafety.EnsureInsideRoot(repo!, Path.Combine(repo!, "sharp", "configs", "translations", map + ".jsonc"), map + ".jsonc");
        var bossPath = PathSafety.EnsureInsideRoot(repo!, Path.Combine(repo!, "sharp", "configs", "bosses", map + ".jsonc"), map + ".jsonc");
        var entWatchPath = PathSafety.EnsureInsideRoot(repo!, Path.Combine(repo!, "sharp", "configs", "entWatches", map + ".jsonc"), map + ".jsonc");
        var mapsPath = PathSafety.EnsureInsideRoot(repo!, Path.Combine(repo!, "sharp", "configs", "maps.json"), "maps.json");
        var mappersPath = PathSafety.EnsureInsideRoot(repo!, Path.Combine(repo!, "sharp", "configs", "mappers.json"), "mappers.json");

        string? cfgText = null;
        var cfgValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(cfgPath))
        {
            try
            {
                cfgText = File.ReadAllText(cfgPath).Replace("\r\n", "\n");
                foreach (var raw in cfgText.Split('\n'))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var m = CfgVarLineRegex.Match(line);
                    if (m.Success)
                    {
                        cfgValues[m.Groups[1].Value] = m.Groups[2].Value.Trim();
                    }
                }
            }
            catch
            {
                cfgText = null;
            }
        }

        string? rewardsHeader = null;
        List<RewardStageRow>? rewardStages = null;
        if (File.Exists(rewardPath))
        {
            try
            {
                var raw = File.ReadAllText(rewardPath);
                var (header, json) = TextHelper.SplitHeader(raw);
                var node = JsonNode.Parse(json, null, LenientJsonOptions)?.AsObject();
                if (node is not null && node.Count > 0)
                {
                    rewardsHeader = header.Replace("\r\n", "\n");
                    var parsed = new List<RewardStageRow>();
                    var ordered = node.OrderBy(kv => int.TryParse(kv.Key, out var n) ? n : int.MaxValue)
                                      .ThenBy(kv => kv.Key, StringComparer.Ordinal);

                    var idx = 1;
                    foreach (var (key, val) in ordered)
                    {
                        if (val is not JsonObject obj)
                        {
                            continue;
                        }

                        var stageNum = int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStage)
                            ? parsedStage
                            : idx;

                        parsed.Add(new RewardStageRow
                        {
                            Stage = stageNum,
                            RankPasses = ReadInt(obj, "rankPasses", 8),
                            RankDamage = ReadInt(obj, "rankDamage", 18000),
                            RankIntern = ReadDouble(obj, "rankIntern", 0.4),
                            EconPasses = ReadInt(obj, "econPasses", 4),
                            EconDamage = ReadInt(obj, "econDamage", 24000),
                            EconIntern = ReadDouble(obj, "econIntern", 0.32),
                        });
                        idx++;
                    }

                    if (parsed.Count > 0)
                    {
                        rewardStages = parsed;
                    }
                }
            }
            catch
            {
                rewardStages = null;
            }
        }

        string? translationsHeader = null;
        JsonObject? translationsRoot = null;
        if (File.Exists(translationPath))
        {
            try
            {
                var raw = File.ReadAllText(translationPath);
                var (header, json) = TextHelper.SplitHeader(raw);
                var node = JsonNode.Parse(json, null, LenientJsonOptions)?.AsObject();
                if (node is not null)
                {
                    translationsHeader = header;
                    translationsRoot = node;
                }
            }
            catch
            {
                translationsRoot = null;
            }
        }

        MapsEntryDefaults? mapsEntry = null;
        if (File.Exists(mapsPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(mapsPath), LenientJsonOptions);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty(map!, out var entry)
                    && entry.ValueKind == JsonValueKind.Object)
                {
                    var times = "-1";
                    if (entry.TryGetProperty("certainTimes", out var ct) && ct.ValueKind == JsonValueKind.Array)
                    {
                        var nums = ct.EnumerateArray()
                                     .Where(e => e.ValueKind == JsonValueKind.Number)
                                     .Select(e => e.GetInt32().ToString(CultureInfo.InvariantCulture))
                                     .ToArray();
                        if (nums.Length > 0)
                        {
                            times = string.Join(", ", nums);
                        }
                    }

                    mapsEntry = new MapsEntryDefaults
                    {
                        Admin = entry.TryGetProperty("admin", out var adm) && adm.ValueKind == JsonValueKind.True,
                        CertainTimes = times,
                        Cooldown = entry.TryGetProperty("cooldown", out var cd) && cd.ValueKind == JsonValueKind.Number ? cd.GetInt32() : 100,
                        Nomination = !entry.TryGetProperty("nomination", out var nom) || nom.ValueKind != JsonValueKind.False,
                        Price = entry.TryGetProperty("price", out var pr) && pr.ValueKind == JsonValueKind.Number ? pr.GetInt32() : 300,
                        RequiredOnline = entry.TryGetProperty("requiredOnline", out var ro) && ro.ValueKind == JsonValueKind.Number ? ro.GetInt32() : 600,
                        RequiredPlayers = entry.TryGetProperty("requiredPlayers", out var rp) && rp.ValueKind == JsonValueKind.Number ? rp.GetInt32() : -1,
                    };
                }
            }
            catch
            {
                mapsEntry = null;
            }
        }

        long[]? authors = null;
        if (File.Exists(mappersPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(mappersPath), LenientJsonOptions);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty(map!, out var arr)
                    && arr.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<long>();
                    foreach (var el in arr.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var id))
                        {
                            list.Add(id);
                        }
                        else if (el.ValueKind == JsonValueKind.String
                                 && long.TryParse(el.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var sid))
                        {
                            list.Add(sid);
                        }
                    }

                    if (list.Count > 0)
                    {
                        authors = [.. list];
                    }
                }
            }
            catch
            {
                authors = null;
            }
        }

        string? bossesHeader = null;
        BossConfigData? bossesData = null;
        if (File.Exists(bossPath))
        {
            try
            {
                var raw = File.ReadAllText(bossPath);
                var (header, json) = TextHelper.SplitHeader(raw);
                var node = JsonNode.Parse(json, null, LenientJsonOptions)?.AsObject();
                if (node is not null)
                {
                    bossesHeader = header.Replace("\r\n", "\n");
                    bossesData = ParseBossConfig(node);
                }
            }
            catch
            {
                bossesData = null;
            }
        }

        string? entWatchHeader = null;
        List<EntWatchItemRow>? entWatchItems = null;
        if (File.Exists(entWatchPath))
        {
            try
            {
                var raw = File.ReadAllText(entWatchPath);
                var (eh, eitems) = EntWatchExtractor.ParseJsonc(raw);
                entWatchHeader = eh;
                entWatchItems = eitems;
            }
            catch
            {
                entWatchItems = null;
            }
        }

        return new ExistingMapConfigs
        {
            CfgPath = File.Exists(cfgPath) ? cfgPath : null,
            CfgText = cfgText,
            CfgValues = cfgValues,
            RewardsPath = File.Exists(rewardPath) ? rewardPath : null,
            RewardsHeader = rewardsHeader,
            RewardStages = rewardStages,
            TranslationsPath = File.Exists(translationPath) ? translationPath : null,
            TranslationsHeader = translationsHeader,
            TranslationsRoot = translationsRoot,
            BossesPath = File.Exists(bossPath) ? bossPath : null,
            BossesHeader = bossesHeader,
            BossesData = bossesData,
            EntWatchPath = File.Exists(entWatchPath) ? entWatchPath : null,
            EntWatchHeader = entWatchHeader,
            EntWatchItems = entWatchItems,
            MapsEntry = mapsEntry,
            Authors = authors,
        };
    }

    private static BossConfigData ParseBossConfig(JsonObject root)
    {
        var data = new BossConfigData
        {
            Proxy = ReadBool(root, "Proxy"),
        };

        if (root["Counters"] is JsonArray counters)
        {
            foreach (var item in counters)
            {
                if (item is not JsonObject obj)
                {
                    continue;
                }

                data.Counters.Add(new BossCounterRow
                {
                    Display = ReadStr(obj, "display"),
                    Iterator = ReadStr(obj, "iterator"),
                    Hitbox = ReadStr(obj, "hitbox"),
                    Counter = ReadStr(obj, "counter"),
                    Backup = ReadStr(obj, "backup"),
                    Mass = ReadOptIntStr(obj, "mass"),
                    Stages = ReadOptIntStr(obj, "stages"),
                    Increase = ReadBool(obj, "increase"),
                    Reverse = ReadBool(obj, "reverse"),
                });
            }
        }

        if (root["Breakables"] is JsonArray breakables)
        {
            foreach (var item in breakables)
            {
                if (item is not JsonObject obj)
                {
                    continue;
                }

                data.Breakables.Add(new BossBreakableRow
                {
                    Display = ReadStr(obj, "display"),
                    Target = ReadStr(obj, "target"),
                    Hitbox = ReadStr(obj, "hitbox"),
                    Count = ReadOptIntStr(obj, "count"),
                    Stages = ReadOptIntStr(obj, "stages"),
                });
            }
        }

        if (root["Monsters"] is JsonArray monsters)
        {
            foreach (var item in monsters)
            {
                if (item is not JsonObject obj)
                {
                    continue;
                }

                data.Monsters.Add(new BossMonsterRow
                {
                    Display = ReadStr(obj, "display"),
                    Identity = ReadStr(obj, "identity"),
                });
            }
        }

        return data;
    }

    private static string ReadStr(JsonObject obj, string key)
        => obj[key] is JsonValue val ? val.ToString() : string.Empty;

    private static string ReadOptIntStr(JsonObject obj, string key)
    {
        if (obj[key] is not JsonValue val)
        {
            return string.Empty;
        }

        if (val.TryGetValue<int>(out var i))
        {
            return i.ToString(CultureInfo.InvariantCulture);
        }

        return val.ToString().Trim();
    }

    private static bool ReadBool(JsonObject obj, string key)
    {
        if (obj[key] is not JsonValue val)
        {
            return false;
        }

        if (val.TryGetValue<bool>(out var b))
        {
            return b;
        }

        return bool.TryParse(val.ToString(), out var parsed) && parsed;
    }

    private static int ReadInt(JsonObject obj, string key, int fallback)
    {
        if (obj[key] is not JsonValue val)
        {
            return fallback;
        }

        if (val.TryGetValue<int>(out var i))
        {
            return i;
        }

        if (val.TryGetValue<double>(out var d))
        {
            return (int)Math.Round(d);
        }

        return int.TryParse(val.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
    }

    private static double ReadDouble(JsonObject obj, string key, double fallback)
    {
        if (obj[key] is not JsonValue val)
        {
            return fallback;
        }

        if (val.TryGetValue<double>(out var d))
        {
            return d;
        }

        return double.TryParse(val.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
    }
}
