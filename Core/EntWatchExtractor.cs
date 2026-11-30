using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ValvePak;
using ValveResourceFormat;
using ValveResourceFormat.ResourceTypes;

namespace VpkToConfigs.Core;

internal sealed record EntWatchIssue(string Severity, string Code, string Subject, string Detail);

internal sealed class EntWatchExtractionResult
{
    public required string MapName { get; init; }
    public required int EntityCount { get; init; }
    public required bool HasPointScript { get; init; }
    public int SkippedPrimaryCount { get; init; }
    public required List<EntWatchItemRow> Items { get; init; }
    public required List<EntWatchIssue> ValidationIssues { get; init; }
}

internal sealed class EntWatchAuditResult
{
    public required string MapName { get; init; }
    public required int EntityCount { get; init; }
    public required List<EntWatchIssue> Issues { get; init; }
}

/// <summary>
/// CS2 ZE EntWatch v28 entity-graph extractor, strict CI validator, and VPK cross-auditor.
/// Produces strictly formatted UTF-8 (no BOM), LF-only JSONC compliant with EntWatch Version v28.
/// </summary>
internal static class EntWatchExtractor
{
    public const string VersionLine = "// EntWatch Version v28";

    private static readonly Regex TemplateSuffixRegex = new(@"&\d+$", RegexOptions.Compiled);

    private static readonly HashSet<string> AllowedItemKeys = new(StringComparer.Ordinal)
    {
        "name", "shortName", "weaponId", "team", "slot", "ui",
        "disabled", "prerequisite", "count", "triggers", "hitboxes", "abilities",
    };

    private static readonly HashSet<string> AllowedAbilityKeys = new(StringComparer.Ordinal)
    {
        "tag", "type", "event", "hammerId", "measure", "container",
        "maxUses", "message", "cooldown", "mode",
    };

    private static readonly HashSet<string> AllowedTypes = new(StringComparer.Ordinal)
    {
        "button", "game_ui", "relay", "breakable", "key",
    };

    private static readonly HashSet<string> AllowedEvents = new(StringComparer.OrdinalIgnoreCase)
    {
        "OnPressed", "OnPlayerUse", "PressedAttack2", "OnTrigger", "OnBreak", "OnStartTouch", "OnEndTouch",
    };

    private static readonly (string Pattern, string Name, string ShortName)[] CommonItemNames =
    [
        ("blizzard", "冰", "冰"),
        ("freeze", "冰", "冰"),
        ("frost", "冰", "冰"),
        ("ice", "冰", "冰"),
        ("heal", "治疗", "治疗"),
        ("cura", "治疗", "治疗"),
        ("cure", "治疗", "治疗"),
        ("medkit", "治疗包", "治疗"),
        ("potion", "血药", "血药"),
        ("fire", "火", "火"),
        ("flame", "火", "火"),
        ("inferno", "火", "火"),
        ("electro", "电", "电"),
        ("thunder", "电", "电"),
        ("lightning", "电", "电"),
        ("bolt", "电", "电"),
        ("wind", "风", "风"),
        ("push", "推力", "推力"),
        ("tornado", "风", "风"),
        ("gravity", "黑洞", "黑洞"),
        ("blackhole", "黑洞", "黑洞"),
        ("darkaga", "暗", "暗"),
        ("dark", "暗", "暗"),
        ("earth", "土", "土"),
        ("wall", "墙", "墙"),
        ("barricade", "墙", "墙"),
        ("ammo", "弹药", "弹药"),
        ("haste", "加速", "加速"),
        ("speed", "加速", "加速"),
        ("poison", "毒", "毒"),
        ("bio", "毒", "毒"),
        ("ultima", "终极", "终极"),
        ("ultimate", "终极", "终极"),
        ("limit", "终极", "终极"),
        ("shield", "护盾", "护盾"),
        ("protect", "护盾", "护盾"),
        ("invis", "隐身", "隐身"),
        ("warp", "秒杀", "秒杀"),
        ("kill", "秒杀", "秒杀"),
        ("confuse", "混乱", "混乱"),
        ("blind", "致盲", "致盲"),
        ("sand", "流沙", "流沙"),
        ("oil", "油", "油"),
        ("mine", "地雷", "地雷"),
        ("water", "水", "水"),
        ("bubble", "泡泡", "泡泡"),
        ("laser", "激光", "激光"),
        ("rocket", "火箭", "火箭"),
        ("minigun", "机枪", "机枪"),
        ("cannon", "炮", "炮"),
        ("sleep", "睡", "睡"),
        ("slow", "减速", "减速"),
        ("teleport", "传送", "传送"),
        ("portal", "传送", "传送"),
        ("key", "钥匙", "钥匙"),
        ("torch", "火把", "火把"),
        ("sword", "剑", "剑"),
        ("axe", "斧", "斧"),
        ("bow", "弓", "弓"),
        ("crossbow", "十字弩", "弩"),
    ];

    private sealed record Conn(string Output, string Target, string Input, string Param, float Delay, int Limit);

    private sealed record Ent(
        string Lump,
        string Hid,
        string Cls,
        string Name,
        string Parent,
        string Origin,
        string Filter,
        string Vscripts,
        Dictionary<string, string> Props,
        List<Conn> Conns)
    {
        public string Prop(string k) => Props.TryGetValue(k, out var v) ? v : string.Empty;
    }

    private sealed class MapWorld
    {
        public List<Ent> Entities { get; }
        public Dictionary<string, Ent> ByHid { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<Ent>> ByName { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<Ent>> ByBaseName { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<Ent>> ByLump { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<Ent> PointTemplates { get; } = [];

        public MapWorld(List<Ent> ents)
        {
            Entities = ents;
            foreach (var e in ents)
            {
                if (!string.IsNullOrEmpty(e.Hid))
                {
                    if (!ByHid.TryGetValue(e.Hid, out var prev) || prev.Lump.Equals("default_ents", StringComparison.OrdinalIgnoreCase))
                    {
                        ByHid[e.Hid] = e;
                    }
                }

                if (!ByLump.TryGetValue(e.Lump, out var ll))
                {
                    ll = [];
                    ByLump[e.Lump] = ll;
                }
                ll.Add(e);

                if (!string.IsNullOrEmpty(e.Name))
                {
                    if (!ByName.TryGetValue(e.Name, out var nl))
                    {
                        nl = [];
                        ByName[e.Name] = nl;
                    }
                    nl.Add(e);

                    var bn = StripSuffix(e.Name);
                    if (!ByBaseName.TryGetValue(bn, out var bl))
                    {
                        bl = [];
                        ByBaseName[bn] = bl;
                    }
                    bl.Add(e);
                }

                if (e.Cls == "point_template")
                {
                    PointTemplates.Add(e);
                }
            }
        }

        public List<Ent> FindByName(string name, string? preferLump)
        {
            if (string.IsNullOrEmpty(name)) return [];
            List<Ent>? found = null;
            if (ByName.TryGetValue(name, out var exact))
            {
                found = exact;
            }
            else
            {
                var bn = StripSuffix(name);
                if (bn.EndsWith('*'))
                {
                    var pfx = bn[..^1];
                    found = Entities.Where(e => e.Name.StartsWith(pfx, StringComparison.OrdinalIgnoreCase)).ToList();
                }
                else if (ByBaseName.TryGetValue(bn, out var baseList))
                {
                    found = baseList;
                }
            }

            if (found is null) return [];
            if (!string.IsNullOrEmpty(preferLump) && found.Count > 1)
            {
                var same = found.Where(e => e.Lump.Equals(preferLump, StringComparison.OrdinalIgnoreCase)).ToList();
                if (same.Count > 0) return same;
            }
            return found;
        }
    }

    // ==================== PUBLIC API ====================

    public static EntWatchExtractionResult ExtractFromVpk(string outerVpkPath, string? targetMapName = null, Action<string>? log = null, bool includePrimaryWeapons = false)
    {
        var (resolvedMap, entities) = LoadEntitiesFromVpk(outerVpkPath, targetMapName, log);
        SynthesizeAddOutputs(entities);

        var hasPointScript = entities.Any(e => e.Cls is "point_script" or "logic_script");
        var world = new MapWorld(entities);
        var (items, skippedPrimary) = AnalyzeEntities(world, includePrimaryWeapons);

        var jsonc = BuildJsonc(items);
        var issues = ValidateJsonc(jsonc);

        return new EntWatchExtractionResult
        {
            MapName = resolvedMap,
            EntityCount = entities.Count,
            HasPointScript = hasPointScript,
            SkippedPrimaryCount = skippedPrimary,
            Items = items,
            ValidationIssues = issues,
        };
    }

    public static EntWatchAuditResult AuditAgainstVpk(IReadOnlyList<EntWatchItemRow> items, string outerVpkPath, string? targetMapName = null, Action<string>? log = null, bool includePrimaryWeapons = false)
    {
        var jsonc = BuildJsonc(items);
        var issues = ValidateJsonc(jsonc);

        var (resolvedMap, entities) = LoadEntitiesFromVpk(outerVpkPath, targetMapName, log);
        SynthesizeAddOutputs(entities);
        var world = new MapWorld(entities);

        AuditItemsAgainstWorld(items, world, issues, includePrimaryWeapons);

        return new EntWatchAuditResult
        {
            MapName = resolvedMap,
            EntityCount = entities.Count,
            Issues = issues,
        };
    }

    public static string DefaultHeader() => string.Join('\n', new[]
    {
        "// entWatch configuration file.",
        VersionLine,
        "",
        "  // 可用字段:",
        "  // name          (string)     -> 名字",
        "  // shortName     (string)     -> 计分板短名",
        "  // weaponId      (string)     -> 武器HammerId",
        "  // team          (int)        -> 3 = 人类, 2 = 僵尸",
        "  // slot          (int)        -> 0 = 主武器, 1 = 副武器, 2 = 匕首, 4 = C4",
        "  // ui            (bool)       -> Hud面板显示",
        "  // disabled      (bool)       -> 禁用",
        "  // prerequisite  (bool)       -> 神器拾取门槛 (默认打开)",
        "  // count         (int)        -> 神器个数 (1..32)",
        "  // triggers      (string[]?)  -> 触发器HammerId",
        "  // hitboxes      (string[]?)  -> 打击框HammerId",
        "  // abilities     (Ability[]?) -> 功能",
        "  //   Ability:",
        "  //     tag       (string?)    -> 使用时提示的标签",
        "  //     type      (string)     -> 类型 ('button', 'game_ui', 'relay', 'breakable', 'key')",
        "  //     event     (string)     -> Output类型 ('OnPressed', 'OnPlayerUse', 'PressedAttack2', 'OnTrigger', 'OnBreak', 'OnStartTouch', 'OnEndTouch')",
        "  //     hammerId  (string)     -> 功能HammerId",
        "  //     measure   (string?)    -> 分体式神器跟踪MeasureMovementId",
        "  //     container (string?)    -> 容器HammerId (Mode 6/7/8 only)",
        "  //     maxUses   (int)        -> 最大使用次数 (Mode 3/4/5)",
        "  //     message   (bool)       -> 提示使用在聊天框",
        "  //     cooldown  (int)        -> 冷却时间 (Mode 2/4/5)",
        "  //     mode      (int)        -> 0 = 无按钮, 1 = 仅提示, 2 = CD型, 3 = 次数型, 4 = 次数+CD型, 5 = 次数后CD, 6 = 燃料(OnHitMin), 7 = 燃料(OnHitMax), 8 = 计数型",
        "",
    }) + "\n";

    /// <summary>
    /// Formats EntWatch items with strict v28 CI compliance:
    /// Line 2 exact version header, UTF-8 no BOM, LF only, strict 2/4/6/8-space indentation,
    /// single-line triggers/hitboxes arrays, and zero trailing commas.
    /// </summary>
    public static string BuildJsonc(IReadOnlyList<EntWatchItemRow> items, string? existingHeader = null)
    {
        var header = NormalizeHeader(existingHeader);
        var sb = new StringBuilder();
        sb.Append(header);
        sb.Append("[\n");

        for (var i = 0; i < items.Count; i++)
        {
            var it = items[i];
            sb.Append("  {\n");

            var fields = new List<string>
            {
                $"    \"name\": {JsonStr(it.Name.Trim())}",
                $"    \"shortName\": {JsonStr(string.IsNullOrWhiteSpace(it.ShortName) ? it.Name.Trim() : it.ShortName.Trim())}",
                $"    \"weaponId\": {JsonStr(it.WeaponId.Trim())}",
            };

            var trigs = ParseIdList(it.Triggers);
            if (trigs.Count > 0)
            {
                fields.Add($"    \"triggers\": [{string.Join(", ", trigs.Select(JsonStr))}]");
            }

            var hitboxes = ParseIdList(it.Hitboxes);
            if (hitboxes.Count > 0)
            {
                fields.Add($"    \"hitboxes\": [{string.Join(", ", hitboxes.Select(JsonStr))}]");
            }

            fields.Add($"    \"team\": {it.Team.ToString(CultureInfo.InvariantCulture)}");
            fields.Add($"    \"slot\": {it.Slot.ToString(CultureInfo.InvariantCulture)}");
            fields.Add($"    \"ui\": {(it.Ui ? "true" : "false")}");

            if (it.Disabled)
            {
                fields.Add("    \"disabled\": true");
            }

            if (it.Prerequisite == false)
            {
                fields.Add("    \"prerequisite\": false");
            }

            var cnt = Math.Clamp(it.Count, 1, 32);
            fields.Add($"    \"count\": {cnt.ToString(CultureInfo.InvariantCulture)}");

            if (it.Abilities.Count > 0)
            {
                var abSb = new StringBuilder();
                abSb.Append("    \"abilities\": [\n");
                for (var j = 0; j < it.Abilities.Count; j++)
                {
                    var ab = it.Abilities[j];
                    abSb.Append("      {\n");
                    var af = new List<string>();
                    if (!string.IsNullOrWhiteSpace(ab.Tag))
                    {
                        af.Add($"        \"tag\": {JsonStr(ab.Tag.Trim())}");
                    }

                    af.Add($"        \"type\": {JsonStr(ab.Type.Trim())}");
                    af.Add($"        \"hammerId\": {JsonStr(ab.HammerId.Trim())}");

                    if (!string.IsNullOrWhiteSpace(ab.Measure))
                    {
                        af.Add($"        \"measure\": {JsonStr(ab.Measure.Trim())}");
                    }

                    af.Add($"        \"event\": {JsonStr(ab.Event.Trim())}");

                    if (ab.Mode is 6 or 7 or 8 && !string.IsNullOrWhiteSpace(ab.Container))
                    {
                        af.Add($"        \"container\": {JsonStr(ab.Container.Trim())}");
                    }

                    af.Add($"        \"message\": {(ab.Message ? "true" : "false")}");

                    if (ab.Mode is 3 or 4 or 5 && int.TryParse(ab.MaxUses.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mu))
                    {
                        af.Add($"        \"maxUses\": {Math.Max(0, mu).ToString(CultureInfo.InvariantCulture)}");
                    }

                    if (ab.Mode is 2 or 4 or 5 && int.TryParse(ab.Cooldown.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cd))
                    {
                        af.Add($"        \"cooldown\": {Math.Max(1, cd).ToString(CultureInfo.InvariantCulture)}");
                    }

                    af.Add($"        \"mode\": {ab.Mode.ToString(CultureInfo.InvariantCulture)}");

                    abSb.Append(string.Join(",\n", af));
                    abSb.Append('\n');
                    abSb.Append(j < it.Abilities.Count - 1 ? "      },\n" : "      }\n");
                }

                abSb.Append("    ]");
                fields.Add(abSb.ToString());
            }

            sb.Append(string.Join(",\n", fields));
            sb.Append('\n');
            sb.Append(i < items.Count - 1 ? "  },\n" : "  }\n");
        }

        sb.Append("]\n");
        return sb.ToString();
    }

    public static (string? Header, List<EntWatchItemRow> Items) ParseJsonc(string rawText)
    {
        var normalized = rawText.Replace("\r\n", "\n");
        var arrIdx = FindRootArrayStart(normalized);
        var header = arrIdx > 0 ? normalized[..arrIdx] : null;
        var stripped = StripJsoncComments(normalized);
        stripped = Regex.Replace(stripped, @",(\s*[\}\]])", "$1");

        var items = new List<EntWatchItemRow>();
        using var doc = JsonDocument.Parse(stripped);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("EntWatch 配置根节点必须是 JSON 数组 []");
        }

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;

            var row = new EntWatchItemRow
            {
                Name = ReadStr(el, "name"),
                ShortName = ReadStr(el, "shortName"),
                WeaponId = ReadStr(el, "weaponId"),
                Team = ReadInt(el, "team", 3),
                Slot = ReadInt(el, "slot", 1),
                Count = ReadInt(el, "count", 1),
                Ui = !el.TryGetProperty("ui", out var uiEl) || uiEl.ValueKind != JsonValueKind.False,
                Disabled = el.TryGetProperty("disabled", out var disEl) && disEl.ValueKind == JsonValueKind.True,
                Prerequisite = el.TryGetProperty("prerequisite", out var prEl) && prEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? prEl.GetBoolean()
                    : null,
                Triggers = ReadStringArrayCsv(el, "triggers"),
                Hitboxes = ReadStringArrayCsv(el, "hitboxes"),
            };

            if (el.TryGetProperty("abilities", out var absEl) && absEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var abEl in absEl.EnumerateArray())
                {
                    if (abEl.ValueKind != JsonValueKind.Object) continue;
                    row.Abilities.Add(new EntWatchAbilityRow
                    {
                        Tag = ReadStr(abEl, "tag"),
                        Type = ReadStr(abEl, "type"),
                        Event = ReadStr(abEl, "event"),
                        HammerId = ReadStr(abEl, "hammerId"),
                        Measure = ReadStr(abEl, "measure"),
                        Container = ReadStr(abEl, "container"),
                        Mode = ReadInt(abEl, "mode", 1),
                        Cooldown = ReadOptIntStr(abEl, "cooldown"),
                        MaxUses = ReadOptIntStr(abEl, "maxUses"),
                        Message = !abEl.TryGetProperty("message", out var msgEl) || msgEl.ValueKind != JsonValueKind.False,
                    });
                }
            }

            items.Add(row);
        }

        return (header, items);
    }

    /// <summary>
    /// Validates raw JSONC text (or file bytes) against every EntWatch v28 CI &amp; runtime rule.
    /// </summary>
    public static List<EntWatchIssue> ValidateJsonc(string text, byte[]? rawBytes = null)
    {
        var issues = new List<EntWatchIssue>();

        if (rawBytes is { Length: >= 3 } && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
        {
            issues.Add(new EntWatchIssue("P1", "CI_UTF8_BOM", "文件编码", "包含 UTF-8 BOM（CI 要求无 BOM UTF-8）"));
        }

        if (text.Contains('\r'))
        {
            issues.Add(new EntWatchIssue("P1", "CI_CRLF", "换行符", "包含 CRLF 回车符（CI 要求纯 LF）"));
        }

        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length < 2 || lines[1] != VersionLine)
        {
            issues.Add(new EntWatchIssue("P0", "CI_VERSION_HEADER", "第 2 行", $"第 2 行必须精确为 '{VersionLine}'，当前为 '{(lines.Length >= 2 ? lines[1] : string.Empty)}'"));
        }

        // Strict v28 indentation check
        bool inArr = false, inItem = false, inAbs = false, inAb = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var ln = lines[i];
            var lnNo = i + 1;
            if (ln.Contains('\t'))
            {
                issues.Add(new EntWatchIssue("P0", "CI_TAB_INDENT", $"第 {lnNo} 行", "禁止使用 TAB 缩进，请使用空格"));
                continue;
            }

            var trim = ln.TrimStart(' ');
            var indent = ln.Length - trim.Length;
            if (trim.Length == 0 || trim.StartsWith("//", StringComparison.Ordinal)) continue;

            if (!inArr)
            {
                if (ln == "[") inArr = true;
                else issues.Add(new EntWatchIssue("P0", "CI_INDENT", $"第 {lnNo} 行", $"根数组 '[' 必须位于第 0 列，实际缩进 {indent}"));
                continue;
            }

            if (!inItem)
            {
                if (ln == "]") inArr = false;
                else if (ln == "  {") inItem = true;
                else issues.Add(new EntWatchIssue("P0", "CI_INDENT", $"第 {lnNo} 行", $"Item '{{' 必须缩进 2 空格，当前: '{ln}'"));
                continue;
            }

            if (inAbs)
            {
                if (!inAb)
                {
                    if (ln is "    ]" or "    ],") inAbs = false;
                    else if (ln == "      {") inAb = true;
                    else issues.Add(new EntWatchIssue("P0", "CI_INDENT", $"第 {lnNo} 行", $"Ability '{{' 必须缩进 6 空格，']' 必须缩进 4 空格"));
                }
                else
                {
                    if (ln is "      }" or "      },") inAb = false;
                    else if (indent != 8) issues.Add(new EntWatchIssue("P0", "CI_INDENT", $"第 {lnNo} 行", $"Ability 字段必须缩进 8 空格，当前 {indent}"));
                }
            }
            else
            {
                if (ln is "  }" or "  },") inItem = false;
                else
                {
                    if (indent != 4) issues.Add(new EntWatchIssue("P0", "CI_INDENT", $"第 {lnNo} 行", $"Item 字段必须缩进 4 空格，当前 {indent}"));
                    if (Regex.IsMatch(trim, "^\"abilities\"\\s*:\\s*\\[\\s*$")) inAbs = true;
                    if (Regex.IsMatch(trim, "^\"(triggers|hitboxes)\"\\s*:\\s*\\[") && !Regex.IsMatch(trim, "\\]\\s*,?\\s*$"))
                    {
                        issues.Add(new EntWatchIssue("P0", "CI_MULTILINE_ARRAY", $"第 {lnNo} 行", "triggers / hitboxes 数组必须写在同一行"));
                    }
                }
            }
        }

        var stripped = StripJsoncComments(text.Replace("\r\n", "\n"));
        if (Regex.IsMatch(stripped, @",\s*[\}\]]"))
        {
            issues.Add(new EntWatchIssue("P0", "CI_TRAILING_COMMA", "JSON 语法", "存在尾随逗号（CI 严格禁止尾逗号）"));
            stripped = Regex.Replace(stripped, @",(\s*[\}\]])", "$1");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(stripped);
        }
        catch (Exception ex)
        {
            issues.Add(new EntWatchIssue("P0", "CI_JSON_PARSE", "JSON 解析", ex.Message));
            return issues;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                issues.Add(new EntWatchIssue("P0", "CI_ROOT_NOT_ARRAY", "根节点", "根节点必须是 JSON 数组 []"));
                return issues;
            }

            var seenWids = new HashSet<string>(StringComparer.Ordinal);
            var idx = 0;
            foreach (var it in doc.RootElement.EnumerateArray())
            {
                idx++;
                if (it.ValueKind != JsonValueKind.Object) continue;
                var name = ReadStr(it, "name");
                var shortName = ReadStr(it, "shortName");
                var wid = ReadStr(it, "weaponId");
                var subj = string.IsNullOrWhiteSpace(name) ? $"神器 #{idx}" : $"{name} ({wid})";

                foreach (var p in it.EnumerateObject())
                {
                    if (!AllowedItemKeys.Contains(p.Name))
                    {
                        issues.Add(new EntWatchIssue("P0", "CI_UNKNOWN_KEY", subj, $"未知/禁止字段 '{p.Name}'（字段名区分大小写）"));
                    }
                }

                foreach (var req in new[] { "name", "shortName", "weaponId", "team", "slot", "count" })
                {
                    if (!it.TryGetProperty(req, out var rv) || (rv.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(rv.GetString())))
                    {
                        issues.Add(new EntWatchIssue("P0", "CI_MISSING_FIELD", subj, $"缺少必填字段 '{req}'"));
                    }
                }

                if (!string.IsNullOrWhiteSpace(wid) && !seenWids.Add(wid))
                {
                    issues.Add(new EntWatchIssue("P0", "CI_DUP_WEAPONID", subj, $"weaponId '{wid}' 重复登记"));
                }

                var team = ReadInt(it, "team", -1);
                var slot = ReadInt(it, "slot", -1);
                var count = ReadInt(it, "count", -1);
                if (team is not (2 or 3)) issues.Add(new EntWatchIssue("P0", "CI_BAD_TEAM", subj, $"team 必须为 2(僵尸) 或 3(人类)，当前为 {team}"));
                if (slot is not (0 or 1 or 2 or 4)) issues.Add(new EntWatchIssue("P0", "CI_BAD_SLOT", subj, $"slot 必须为 0/1/2/4，当前为 {slot}"));
                if (count < 1) issues.Add(new EntWatchIssue("P0", "CI_BAD_COUNT", subj, $"count 必须 >= 1，当前为 {count}"));
                else if (count > 32) issues.Add(new EntWatchIssue("P2", "RUNTIME_COUNT_CLAMP", subj, $"count={count} 超过 32，运行期会被截断为 32"));

                if (name.StartsWith("[PR#]", StringComparison.Ordinal) || shortName.StartsWith("[PR#]", StringComparison.Ordinal))
                {
                    issues.Add(new EntWatchIssue("P2", "HUD_RAW_NAME", subj, "名称仍为原始 [PR#] 靶名，建议改为简短中文名"));
                }

                var abs = it.TryGetProperty("abilities", out var abEl) && abEl.ValueKind == JsonValueKind.Array
                    ? abEl.EnumerateArray().ToList()
                    : [];
                var prereqFalse = it.TryGetProperty("prerequisite", out var prEl) && prEl.ValueKind == JsonValueKind.False;
                var disabled = it.TryGetProperty("disabled", out var disEl) && disEl.ValueKind == JsonValueKind.True;
                var uiOn = !it.TryGetProperty("ui", out var uiEl) || uiEl.ValueKind != JsonValueKind.False;

                if (abs.Count == 0 && slot != 2 && !prereqFalse && !disabled)
                {
                    issues.Add(new EntWatchIssue("P0", "RUNTIME_EMPTY_ABILITIES", subj, "地面拾取神器空 abilities 且未设 prerequisite: false，运行期会拒捡"));
                }

                if (abs.Count > 3 && uiOn)
                {
                    issues.Add(new EntWatchIssue("P2", "HUD_GT3_ABILITIES", subj, $"含 {abs.Count} 个技能，HUD 最多显示前 3 个"));
                }

                var abIdx = 0;
                foreach (var ab in abs)
                {
                    abIdx++;
                    var asubj = $"{subj} 技能#{abIdx}";
                    foreach (var p in ab.EnumerateObject())
                    {
                        if (!AllowedAbilityKeys.Contains(p.Name))
                        {
                            issues.Add(new EntWatchIssue("P0", "CI_UNKNOWN_AB_KEY", asubj, $"技能含未知/禁止字段 '{p.Name}'"));
                        }
                    }

                    foreach (var req in new[] { "type", "hammerId", "event", "mode" })
                    {
                        if (!ab.TryGetProperty(req, out var rv) || (rv.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(rv.GetString())))
                        {
                            issues.Add(new EntWatchIssue("P0", "CI_MISSING_AB_FIELD", asubj, $"技能缺少必填字段 '{req}'"));
                        }
                    }

                    var tp = ReadStr(ab, "type");
                    var ev = ReadStr(ab, "event");
                    var md = ReadInt(ab, "mode", -1);

                    if (tp == "trigger")
                    {
                        issues.Add(new EntWatchIssue("P0", "RUNTIME_UNSUPPORTED_TRIGGER", asubj, "运行期不支持 type='trigger'，会导致整把神器失效"));
                    }
                    else if (!AllowedTypes.Contains(tp))
                    {
                        issues.Add(new EntWatchIssue("P0", "CI_BAD_TYPE", asubj, $"不支持的 type '{tp}'"));
                    }

                    if (!AllowedEvents.Contains(ev))
                    {
                        issues.Add(new EntWatchIssue("P0", "CI_BAD_EVENT", asubj, $"event '{ev}' 不在白名单内"));
                    }
                    else if (ev is not ("OnPressed" or "OnPlayerUse" or "PressedAttack2" or "OnTrigger" or "OnBreak" or "OnStartTouch" or "OnEndTouch"))
                    {
                        issues.Add(new EntWatchIssue("P2", "EVENT_CASE", asubj, $"event '{ev}' 大小写不规范"));
                    }

                    if (tp == "game_ui" && !ev.Equals("PressedAttack2", StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(new EntWatchIssue("P0", "CI_GAMEUI_EVENT", asubj, $"game_ui 的 event 仅允许 'PressedAttack2'，当前为 '{ev}'"));
                    }

                    if (tp == "button" && md is 0 or 9)
                    {
                        issues.Add(new EntWatchIssue("P0", "RUNTIME_BUTTON_MODE", asubj, $"button 不可使用 mode {md}（会导致整把神器无法拾取）"));
                    }

                    if (ab.TryGetProperty("tag", out var tagEl) && string.IsNullOrEmpty(tagEl.GetString()))
                    {
                        issues.Add(new EntWatchIssue("P0", "CI_EMPTY_TAG", asubj, "tag 不可为空字符串（不写或填非空文本）"));
                    }

                    if (abs.Count > 1 && (!ab.TryGetProperty("tag", out var t2) || string.IsNullOrWhiteSpace(t2.GetString())))
                    {
                        issues.Add(new EntWatchIssue("P2", "HUD_MISSING_TAG", asubj, "多技能神器建议填写 tag，避免 HUD 显示裸 HammerID"));
                    }

                    var hasCd = ab.TryGetProperty("cooldown", out var cdEl);
                    var hasMu = ab.TryGetProperty("maxUses", out var muEl);
                    var hasCt = ab.TryGetProperty("container", out var ctEl);

                    if (md is 2 or 4 or 5)
                    {
                        if (!hasCd || !cdEl.TryGetInt32(out var cdv) || cdv < 1)
                            issues.Add(new EntWatchIssue("P0", "CI_MISSING_CD", asubj, $"mode {md} 必须配置 cooldown >= 1"));
                        else if (cdv > 150)
                            issues.Add(new EntWatchIssue("P2", "HUD_LONG_CD", asubj, $"cooldown={cdv} > 150 时 HUD 会隐藏倒计时"));
                    }
                    else if (hasCd)
                    {
                        issues.Add(new EntWatchIssue("P0", "CI_CONFLICT_CD", asubj, $"mode {md} 禁止填写 cooldown（CI 报 conflict cooldown）"));
                    }

                    if (md is 3 or 4 or 5)
                    {
                        if (!hasMu || !muEl.TryGetInt32(out var muv) || muv < 0)
                            issues.Add(new EntWatchIssue("P0", "CI_MISSING_MAXUSES", asubj, $"mode {md} 必须配置 maxUses >= 0"));
                    }
                    else if (hasMu)
                    {
                        issues.Add(new EntWatchIssue("P0", "CI_CONFLICT_MAXUSES", asubj, $"mode {md} 禁止填写 maxUses（CI 报 conflict maxUse）"));
                    }

                    if (md is 6 or 7 or 8)
                    {
                        if (!hasCt || string.IsNullOrWhiteSpace(ctEl.GetString()))
                            issues.Add(new EntWatchIssue("P0", "CI_MISSING_CONTAINER", asubj, $"mode {md} 必须填写 math_counter 的 container HammerID"));
                        if (tp != "button")
                            issues.Add(new EntWatchIssue("P0", "RUNTIME_CONTAINER_TYPE", asubj, $"container 模式 (mode {md}) 仅对 type='button' 生效"));
                    }
                    else if (hasCt)
                    {
                        issues.Add(new EntWatchIssue("P0", "CI_CONFLICT_CONTAINER", asubj, $"mode {md} 禁止填写 container"));
                    }
                }
            }
        }

        return issues;
    }

    // ==================== VPK LOADER ====================

    private static (string MapName, List<Ent> Entities) LoadEntitiesFromVpk(string outerVpkPath, string? targetMapName, Action<string>? log)
    {
        var entities = new List<Ent>();
        using var outer = new Package();
        outer.Read(outerVpkPath);

        if (outer.Entries is null || !outer.Entries.TryGetValue("vpk", out var mapVpks) || mapVpks.Count == 0)
        {
            throw new InvalidDataException("外层 VPK 中未找到内嵌地图 .vpk 文件。");
        }

        var chosen = mapVpks.FirstOrDefault(e =>
            !string.IsNullOrWhiteSpace(targetMapName)
            && e.FileName.Equals(targetMapName, StringComparison.OrdinalIgnoreCase))
            ?? mapVpks.FirstOrDefault(e => !e.FileName.EndsWith("_skybox", StringComparison.OrdinalIgnoreCase))
            ?? mapVpks[0];

        log?.Invoke($"正在解包 EntWatch 实体: {chosen.GetFullPath()} ...");

        outer.ReadEntry(chosen, out var mapBytes);
        using var ms = new MemoryStream(mapBytes);
        using var inner = new Package();
        inner.SetFileName(chosen.FileName + ".vpk");
        inner.Read(ms);

        if (inner.Entries is not null && inner.Entries.TryGetValue("vents_c", out var vents))
        {
            foreach (var vent in vents)
            {
                try
                {
                    inner.ReadEntry(vent, out var vb);
                    using var vs = new MemoryStream(vb);
                    using var res = new Resource();
                    res.FileName = vent.FileName + ".vents_c";
                    res.Read(vs);

                    if (res.DataBlock is not EntityLump lump) continue;
                    var lumpName = vent.FileName;

                    foreach (var e in lump.GetEntities())
                    {
                        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in e.Properties)
                        {
                            props[kv.Key] = kv.Value?.ToString() ?? string.Empty;
                        }

                        string GetP(string k) => props.TryGetValue(k, out var v) ? v : string.Empty;
                        var originStr = ExtractOriginString(e);

                        var conns = new List<Conn>();
                        foreach (var c in e.Connections ?? [])
                        {
                            conns.Add(new Conn(
                                c.OutputName ?? string.Empty,
                                CleanName(c.TargetName),
                                c.InputName ?? string.Empty,
                                CleanName(c.OverrideParam),
                                c.Delay,
                                c.TimesToFire));
                        }

                        entities.Add(new Ent(
                            lumpName,
                            GetP("hammeruniqueid"),
                            GetP("classname").ToLowerInvariant(),
                            CleanName(GetP("targetname")),
                            CleanName(GetP("parentname")),
                            originStr,
                            CleanName(GetP("filtername")),
                            GetP("vscripts"),
                            props,
                            conns));
                    }
                }
                catch (Exception ex)
                {
                    log?.Invoke($"! 跳过异常实体块 {vent.GetFullPath()}: {ex.Message}");
                }
            }
        }

        return (chosen.FileName, entities);
    }

    private static string ExtractOriginString(EntityLump.Entity e)
    {
        try
        {
            var raw = e.GetStringProperty("origin");
            if (!string.IsNullOrWhiteSpace(raw) && !raw.Contains("Array", StringComparison.OrdinalIgnoreCase))
            {
                return raw;
            }
        }
        catch { }

        foreach (var kv in e.Properties)
        {
            if (!kv.Key.Equals("origin", StringComparison.OrdinalIgnoreCase)) continue;
            var obj = kv.Value;
            if (obj is null) continue;
            if (obj is System.Collections.IEnumerable seq)
            {
                var nums = new List<string>();
                foreach (var item in seq)
                {
                    if (item is null) continue;
                    var s = item.ToString() ?? string.Empty;
                    if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    {
                        nums.Add(s);
                    }
                    else if (item is KeyValuePair<string, ValveKeyValue.KVObject> kvp)
                    {
                        var sv = kvp.Value?.ToString() ?? string.Empty;
                        if (double.TryParse(sv, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) nums.Add(sv);
                    }
                }
                if (nums.Count >= 3) return $"{nums[0]} {nums[1]} {nums[2]}";
            }

            var str = obj.ToString() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(str) && !str.Contains("Array", StringComparison.OrdinalIgnoreCase)) return str;
        }

        return string.Empty;
    }

    private static void SynthesizeAddOutputs(List<Ent> entities)
    {
        var byName = entities
            .Where(e => !string.IsNullOrEmpty(e.Name))
            .GroupBy(e => StripSuffix(e.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var added = new List<(Ent Target, Conn Conn)>();
        foreach (var e in entities)
        {
            foreach (var c in e.Conns)
            {
                if (!c.Input.Equals("AddOutput", StringComparison.OrdinalIgnoreCase)) continue;
                var p = c.Param.Trim();
                var sp = p.IndexOf(' ');
                if (sp <= 0) continue;
                var outName = p[..sp].Trim();
                if (!outName.StartsWith("On", StringComparison.OrdinalIgnoreCase)) continue;
                var rest = p[(sp + 1)..].Trim();
                var sep = rest.Contains('\x1b') ? '\x1b' : (rest.Contains('>') ? '>' : (rest.Contains(':') ? ':' : ','));
                var parts = rest.Split(sep);
                if (parts.Length < 2) continue;

                var dynTarget = CleanName(parts[0]);
                var dynInput = parts[1].Trim();
                var dynParam = parts.Length > 2 ? CleanName(parts[2]) : string.Empty;
                float dynDelay = 0;
                if (parts.Length > 3) float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out dynDelay);
                var dynLimit = -1;
                if (parts.Length > 4) int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out dynLimit);

                var synth = new Conn(outName, dynTarget, dynInput, dynParam, dynDelay, dynLimit);
                if (c.Target.Equals("!self", StringComparison.OrdinalIgnoreCase))
                {
                    added.Add((e, synth));
                }
                else if (byName.TryGetValue(StripSuffix(c.Target), out var tlist))
                {
                    foreach (var te in tlist) added.Add((te, synth));
                }
            }
        }

        foreach (var (te, sc) in added) te.Conns.Add(sc);
    }

    // ==================== V3+ ENTITY GRAPH EXTRACTOR ====================

    private static (List<EntWatchItemRow> Items, int SkippedPrimaryCount) AnalyzeEntities(MapWorld w, bool includePrimaryWeapons)
    {
        var globallyUnlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in w.Entities)
        {
            foreach (var c in e.Conns)
            {
                if (c.Input.Equals("Unlock", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Enable", StringComparison.OrdinalIgnoreCase))
                {
                    globallyUnlocked.Add(StripSuffix(c.Target == "!self" ? e.Name : c.Target));
                }
            }
        }

        var results = new List<EntWatchItemRow>();
        var seenWids = new HashSet<string>(StringComparer.Ordinal);
        var skippedPrimary = 0;

        var orderedWeapons = w.Entities
            .Where(e => !string.IsNullOrEmpty(e.Hid) && WeaponSlot(e.Cls) >= 0)
            .OrderBy(e => e.Lump.Equals("default_ents", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var weap in orderedWeapons)
        {
            if (!seenWids.Add(weap.Hid)) continue;

            var slot = WeaponSlot(weap.Cls);
            if (!includePrimaryWeapons && slot == 0)
            {
                skippedPrimary++;
                continue;
            }
            var isSubLump = !weap.Lump.Equals("default_ents", StringComparison.OrdinalIgnoreCase);
            var sameLump = isSubLump && w.ByLump.TryGetValue(weap.Lump, out var sl) ? sl : [];

            var triggers = slot == 2 ? FindKnifeTriggers(weap, sameLump, w) : [];
            var team = DetermineTeam(weap, slot, triggers, w);
            var hitboxes = FindHitboxes(weap, sameLump, w);

            var abilities = ExtractAbilities(weap, isSubLump, sameLump, w, globallyUnlocked);

            // Auto-assign readable Chinese/clean display name & shortName
            var (displayName, shortName) = GuessDisplayName(weap, team);

            var item = new EntWatchItemRow
            {
                Name = displayName,
                ShortName = shortName,
                WeaponId = weap.Hid,
                Team = team,
                Slot = slot,
                Count = 1,
                Ui = true,
                Disabled = false,
                Prerequisite = (abilities.Count == 0 && slot != 2) ? false : null,
                Triggers = string.Join(", ", triggers),
                Hitboxes = string.Join(", ", hitboxes),
            };

            // Auto-assign tags if multiple abilities
            for (var i = 0; i < abilities.Count; i++)
            {
                if (abilities.Count > 1 && string.IsNullOrWhiteSpace(abilities[i].Tag))
                {
                    abilities[i].Tag = $"技能{i + 1}";
                }
                item.Abilities.Add(abilities[i]);
            }

            results.Add(item);
        }

        // Order cleanly: Human (3) first, then Zombie (2), then by slot & name
        var ordered = results
            .OrderByDescending(x => x.Team)
            .ThenBy(x => x.Slot)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (ordered, skippedPrimary);
    }

    private static List<EntWatchAbilityRow> ExtractAbilities(Ent weap, bool isSubLump, List<Ent> sameLump, MapWorld w, HashSet<string> globallyUnlocked)
    {
        var abilities = new List<EntWatchAbilityRow>();
        var usedHids = new HashSet<string>(StringComparer.Ordinal);

        // 1. Measure-movement mapping (supports multi-hop parent chains + SetMeasureTarget!)
        var measureByBtnHid = BuildMeasureMapForWeapon(weap, isSubLump, w);

        var candButtons = new List<(Ent Btn, string? Measure)>();
        foreach (var kv in measureByBtnHid)
        {
            if (w.ByHid.TryGetValue(kv.Key, out var mb))
            {
                candButtons.Add((mb, kv.Value));
            }
        }

        var directKids = w.Entities.Where(e =>
            e.Cls is "func_button" or "func_rot_button" or "func_physbox" &&
            (IsParentedTo(e, weap, w) || (isSubLump && e.Lump.Equals(weap.Lump, StringComparison.OrdinalIgnoreCase) && e.Cls is "func_button" or "func_rot_button")))
            .ToList();

        foreach (var b in directKids)
        {
            if (b.Cls == "func_physbox" && !b.Conns.Any(c => c.Output.Equals("OnPlayerUse", StringComparison.OrdinalIgnoreCase) || c.Output.Equals("OnPressed", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (candButtons.Any(x => x.Btn.Hid == b.Hid)) continue;

            string? meas = null;
            if (!IsParentedTo(b, weap, w) && measureByBtnHid.TryGetValue(b.Hid, out var mh)) meas = mh;
            candButtons.Add((b, meas));
        }

        foreach (var (btn, meas) in candButtons)
        {
            if (string.IsNullOrEmpty(btn.Hid) || !usedHids.Add(btn.Hid)) continue;
            var ev = (btn.Cls == "func_physbox" || btn.Conns.Any(c => c.Output.Equals("OnPlayerUse", StringComparison.OrdinalIgnoreCase)))
                ? "OnPlayerUse"
                : "OnPressed";
            var (mode, cd, mu, cont) = AnalyzeAbilityChain(btn, ev, "button", w, globallyUnlocked);
            if (mode == 0) mode = 1;

            abilities.Add(new EntWatchAbilityRow
            {
                Type = "button",
                Event = ev,
                HammerId = btn.Hid,
                Measure = meas ?? string.Empty,
                Container = cont ?? string.Empty,
                Mode = mode,
                Cooldown = cd?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                MaxUses = mu?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                Message = true,
            });
        }

        // 2. game_ui activated on weapon pickup
        var uiTargets = weap.Conns
            .Where(c => c.Output.Equals("OnPlayerPickup", StringComparison.OrdinalIgnoreCase) && c.Input.Equals("Activate", StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Target)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var foundGameUi = false;
        foreach (var ut in uiTargets)
        {
            var uiEnt = w.FindByName(ut, weap.Lump).FirstOrDefault(e => e.Cls == "logic_case" && e.Vscripts.Equals("game_ui", StringComparison.OrdinalIgnoreCase));
            if (uiEnt is null || string.IsNullOrEmpty(uiEnt.Hid)) continue;
            foundGameUi = true;

            var otherRelays = new List<Ent>();
            foreach (var c in uiEnt.Conns)
            {
                if (!c.Output.StartsWith("OnCase", StringComparison.OrdinalIgnoreCase)) continue;
                if (c.Output.Equals("OnCase16", StringComparison.OrdinalIgnoreCase)) continue;
                if (!c.Input.Equals("Trigger", StringComparison.OrdinalIgnoreCase)) continue;
                var rel = w.FindByName(c.Target, uiEnt.Lump).FirstOrDefault(e => e.Cls == "logic_relay");
                if (rel is not null && !string.IsNullOrEmpty(rel.Hid)) otherRelays.Add(rel);
            }

            var selfLockOther = otherRelays.Where(HasSelfLockOrKill).DistinctBy(r => r.Hid).ToList();
            var hasAttack2 = uiEnt.Conns.Any(c => c.Output.Equals("OnCase16", StringComparison.OrdinalIgnoreCase));

            if (hasAttack2 && usedHids.Add(uiEnt.Hid))
            {
                var (mode, cd, mu, _) = AnalyzeAbilityChain(uiEnt, "OnCase16", "game_ui", w, globallyUnlocked);
                abilities.Add(new EntWatchAbilityRow
                {
                    Type = "game_ui",
                    Event = "PressedAttack2",
                    HammerId = uiEnt.Hid,
                    Mode = mode,
                    Cooldown = cd?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    MaxUses = mu?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    Message = true,
                });
            }

            foreach (var rel in selfLockOther)
            {
                if (!usedHids.Add(rel.Hid)) continue;
                var (mode, cd, mu, _) = AnalyzeAbilityChain(rel, "OnTrigger", "relay", w, globallyUnlocked);
                abilities.Add(new EntWatchAbilityRow
                {
                    Type = "relay",
                    Event = "OnTrigger",
                    HammerId = rel.Hid,
                    Mode = mode,
                    Cooldown = cd?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    MaxUses = mu?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    Message = true,
                });
            }

            if (!hasAttack2 && selfLockOther.Count == 0 && usedHids.Add(uiEnt.Hid))
            {
                abilities.Add(new EntWatchAbilityRow
                {
                    Type = "game_ui",
                    Event = "PressedAttack2",
                    HammerId = uiEnt.Hid,
                    Mode = 0,
                    Message = false,
                });
            }
        }

        // 3. Script-driven sub-lump logic_relay (no button & no game_ui)
        if (candButtons.Count == 0 && !foundGameUi && isSubLump)
        {
            var lumpRelays = sameLump.Where(e => e.Cls == "logic_relay" && !string.IsNullOrEmpty(e.Hid)).ToList();
            var picked = lumpRelays.Where(r =>
                r.Name.Contains("entwatch", StringComparison.OrdinalIgnoreCase) ||
                r.Name.Contains("_use", StringComparison.OrdinalIgnoreCase) ||
                r.Name.Contains("relay", StringComparison.OrdinalIgnoreCase) ||
                HasSelfLockOrKill(r) ||
                lumpRelays.Count == 1).ToList();

            foreach (var rel in picked)
            {
                if (rel.Conns.Any(c => c.Output.Equals("OnSpawn", StringComparison.OrdinalIgnoreCase))
                    && !rel.Conns.Any(c => c.Output.Equals("OnTrigger", StringComparison.OrdinalIgnoreCase))
                    && !rel.Name.Contains("entwatch", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!usedHids.Add(rel.Hid)) continue;
                var (mode, cd, mu, _) = AnalyzeAbilityChain(rel, "OnTrigger", "relay", w, globallyUnlocked);
                abilities.Add(new EntWatchAbilityRow
                {
                    Type = "relay",
                    Event = "OnTrigger",
                    HammerId = rel.Hid,
                    Mode = mode,
                    Cooldown = cd?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    MaxUses = mu?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    Message = true,
                });
            }
        }

        // 4. Breakable physbox
        foreach (var pb in w.Entities.Where(e => e.Cls == "func_physbox" && IsParentedTo(e, weap, w) && e.Conns.Any(c => c.Output.Equals("OnBreak", StringComparison.OrdinalIgnoreCase))))
        {
            if (string.IsNullOrEmpty(pb.Hid) || !usedHids.Add(pb.Hid)) continue;
            abilities.Add(new EntWatchAbilityRow
            {
                Type = "breakable",
                Event = "OnBreak",
                HammerId = pb.Hid,
                Mode = 0,
                Message = false,
            });
        }

        return abilities;
    }

    private static Dictionary<string, string> BuildMeasureMapForWeapon(Ent weap, bool isSubLump, MapWorld w)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var setByWeap = new HashSet<string>(
            weap.Conns.Where(c => c.Input.Equals("SetMeasureTarget", StringComparison.OrdinalIgnoreCase)).Select(c => StripSuffix(c.Target)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var mm in w.Entities.Where(e => e.Cls == "logic_measure_movement" && !string.IsNullOrEmpty(e.Hid)))
        {
            var mt = CleanName(mm.Prop("measuretarget"));
            var tg = CleanName(mm.Prop("target"));
            if (string.IsNullOrEmpty(tg)) continue;

            var matchesWeap =
                setByWeap.Contains(StripSuffix(mm.Name)) ||
                (!string.IsNullOrEmpty(weap.Name) && !string.IsNullOrEmpty(mt) && SameEntityName(mt, weap.Name)) ||
                (isSubLump && mm.Lump.Equals(weap.Lump, StringComparison.OrdinalIgnoreCase));

            if (!matchesWeap && !string.IsNullOrEmpty(mt))
            {
                var mtEnt = w.FindByName(mt, mm.Lump).FirstOrDefault();
                if (mtEnt is not null && IsParentedTo(mtEnt, weap, w)) matchesWeap = true;
            }
            if (!matchesWeap) continue;

            foreach (var b in w.Entities.Where(e => e.Cls is "func_button" or "func_rot_button" or "func_physbox" && !string.IsNullOrEmpty(e.Hid)))
            {
                if (b.Cls == "func_physbox" && !b.Conns.Any(c => c.Output.Equals("OnPlayerUse", StringComparison.OrdinalIgnoreCase))) continue;
                if (IsParentedTo(b, weap, w)) continue;

                // Walk up to 4 parent hops from button to see if it attaches to mm.Target
                var attachedToTg = SameEntityName(b.Name, tg);
                if (!attachedToTg)
                {
                    var cur = b;
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (var hop = 0; hop < 4 && !string.IsNullOrEmpty(cur.Parent); hop++)
                    {
                        if (SameEntityName(cur.Parent, tg))
                        {
                            attachedToTg = true;
                            break;
                        }
                        if (!seen.Add(cur.Parent)) break;
                        var next = w.FindByName(cur.Parent, cur.Lump).FirstOrDefault();
                        if (next is null) break;
                        cur = next;
                    }
                }

                if (attachedToTg && !map.ContainsKey(b.Hid))
                {
                    map[b.Hid] = mm.Hid;
                }
            }
        }

        return map;
    }

    private static List<string> FindHitboxes(Ent weap, List<Ent> sameLump, MapWorld w)
    {
        var res = new List<string>();
        foreach (var e in w.Entities)
        {
            if (e.Cls != "func_physbox" || string.IsNullOrEmpty(e.Hid)) continue;
            if (!IsParentedTo(e, weap, w) && !(sameLump.Count > 0 && e.Lump.Equals(weap.Lump, StringComparison.OrdinalIgnoreCase))) continue;
            if (e.Conns.Any(c => c.Output.Equals("OnPlayerUse", StringComparison.OrdinalIgnoreCase))) continue;
            int.TryParse(e.Prop("health"), NumberStyles.Any, CultureInfo.InvariantCulture, out var hp);
            var hasDamaged = e.Conns.Any(c => c.Output.Equals("OnDamaged", StringComparison.OrdinalIgnoreCase) || c.Output.Equals("OnHealthChanged", StringComparison.OrdinalIgnoreCase));
            var namedHitbox = e.Name.Contains("hitbox", StringComparison.OrdinalIgnoreCase) || e.Name.Contains("armor", StringComparison.OrdinalIgnoreCase);
            if ((hasDamaged && hp >= 100) || (namedHitbox && hp >= 100))
            {
                if (!res.Contains(e.Hid)) res.Add(e.Hid);
            }
        }
        return res;
    }

    private static List<string> FindKnifeTriggers(Ent weap, List<Ent> sameLump, MapWorld w)
    {
        var res = new List<string>();
        var exitTrigs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in weap.Conns.Where(x => x.Output.Equals("OnPlayerPickup", StringComparison.OrdinalIgnoreCase) && x.Input.Equals("Enable", StringComparison.OrdinalIgnoreCase)))
        {
            exitTrigs.Add(StripSuffix(c.Target));
        }

        bool IsEffectTrig(Ent t)
        {
            var nm = t.Name.ToLowerInvariant();
            if (nm.Contains("hurt") || nm.Contains("push") || nm.Contains("blind") || nm.Contains("burn") || nm.Contains("slow") || nm.Contains("heal") || nm.Contains("damage") || nm.Contains("freeze") || nm.Contains("attack"))
                return true;
            if (t.Conns.Any(c => c.Target.Contains("blind", StringComparison.OrdinalIgnoreCase) || c.Target.Contains("hurt", StringComparison.OrdinalIgnoreCase) || c.Target.Contains("particle", StringComparison.OrdinalIgnoreCase))
                && !t.Conns.Any(c => c.Target.Contains("strip", StringComparison.OrdinalIgnoreCase) || c.Target.Contains("equip", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Use", StringComparison.OrdinalIgnoreCase)))
                return true;
            return false;
        }

        bool IsPickupTrig(Ent t)
        {
            if (string.IsNullOrEmpty(t.Hid)) return false;
            if (t.Cls is not ("trigger_once" or "trigger_multiple" or "trigger_teleport")) return false;
            if (exitTrigs.Contains(StripSuffix(t.Name))) return false;
            if (IsEffectTrig(t)) return false;

            var strips = t.Conns.Any(c =>
                c.Target.Contains("strip", StringComparison.OrdinalIgnoreCase) ||
                c.Param.Contains("strip", StringComparison.OrdinalIgnoreCase) ||
                c.Target.Contains("weapon_0", StringComparison.OrdinalIgnoreCase) ||
                c.Target.Contains("equip", StringComparison.OrdinalIgnoreCase) ||
                c.Target.Contains("drop", StringComparison.OrdinalIgnoreCase) ||
                c.Input.Equals("TriggerForActivatedPlayer", StringComparison.OrdinalIgnoreCase) ||
                c.Input.Equals("Use", StringComparison.OrdinalIgnoreCase) ||
                c.Input.Equals("ForceSpawn", StringComparison.OrdinalIgnoreCase));

            var namedPickup = t.Name.Contains("pickup", StringComparison.OrdinalIgnoreCase) ||
                              t.Name.Contains("strip", StringComparison.OrdinalIgnoreCase) ||
                              t.Name.Contains("no_knife", StringComparison.OrdinalIgnoreCase) ||
                              t.Name.Contains("knife", StringComparison.OrdinalIgnoreCase) ||
                              t.Name.Contains("pick", StringComparison.OrdinalIgnoreCase);

            var disabledOnPickup = weap.Conns.Any(c =>
                c.Output.Equals("OnPlayerPickup", StringComparison.OrdinalIgnoreCase) &&
                (c.Input.Equals("Kill", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Disable", StringComparison.OrdinalIgnoreCase)) &&
                SameEntityName(c.Target, t.Name));

            return strips || namedPickup || disabledOnPickup;
        }

        foreach (var t in sameLump)
        {
            if (IsPickupTrig(t) && !res.Contains(t.Hid)) res.Add(t.Hid);
        }

        foreach (var c in weap.Conns.Where(x => x.Output.Equals("OnPlayerPickup", StringComparison.OrdinalIgnoreCase) && (x.Input.Equals("Kill", StringComparison.OrdinalIgnoreCase) || x.Input.Equals("Disable", StringComparison.OrdinalIgnoreCase))))
        {
            foreach (var t in w.FindByName(c.Target, weap.Lump))
            {
                if (t.Cls is "trigger_once" or "trigger_multiple" or "trigger_teleport" && !string.IsNullOrEmpty(t.Hid) && !res.Contains(t.Hid) && !exitTrigs.Contains(StripSuffix(t.Name)) && !IsEffectTrig(t))
                {
                    res.Add(t.Hid);
                }
            }
        }

        if (res.Count == 0)
        {
            foreach (var t in w.Entities.Where(e => e.Cls is "trigger_once" or "trigger_multiple" && IsParentedTo(e, weap, w)))
            {
                if (!IsEffectTrig(t) && !string.IsNullOrEmpty(t.Hid) && !res.Contains(t.Hid)) res.Add(t.Hid);
            }
        }

        if (res.Count == 0 && w.ByLump.TryGetValue("default_ents", out var defEnts))
        {
            var wPos = ParseVec(weap.Origin);
            if (wPos.HasValue && weap.Lump.Equals("default_ents", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var t in defEnts)
                {
                    if (!IsPickupTrig(t)) continue;
                    var tPos = ParseVec(t.Origin);
                    if (tPos.HasValue && Dist(wPos.Value, tPos.Value) <= 128 && !res.Contains(t.Hid))
                        res.Add(t.Hid);
                }

                if (res.Count == 0)
                {
                    foreach (var t in defEnts.Where(x => x.Cls == "trigger_teleport" && !exitTrigs.Contains(StripSuffix(x.Name))))
                    {
                        var destName = CleanName(t.Prop("target"));
                        if (string.IsNullOrEmpty(destName)) continue;
                        var dest = w.FindByName(destName, t.Lump).FirstOrDefault();
                        var dPos = dest is not null ? ParseVec(dest.Origin) : null;
                        if (dPos.HasValue && Dist(wPos.Value, dPos.Value) <= 128 && !res.Contains(t.Hid))
                            res.Add(t.Hid);
                    }
                }
            }

            if (res.Count == 0 && !weap.Lump.Equals("default_ents", StringComparison.OrdinalIgnoreCase))
            {
                var pts = w.PointTemplates
                    .Where(pt => pt.Prop("entitylumpname").Contains(weap.Lump, StringComparison.OrdinalIgnoreCase))
                    .Select(pt => pt.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var t in w.Entities.Where(x => x.Cls is "trigger_once" or "trigger_multiple" or "trigger_teleport"))
                {
                    if (t.Conns.Any(c => c.Input.Contains("Spawn", StringComparison.OrdinalIgnoreCase) && pts.Contains(c.Target)) && !string.IsNullOrEmpty(t.Hid) && !res.Contains(t.Hid))
                    {
                        res.Add(t.Hid);
                    }
                }
            }
        }

        return res;
    }

    private static int DetermineTeam(Ent weap, int slot, List<string> triggers, MapWorld w)
    {
        if (slot == 4) return 2;

        foreach (var tid in triggers)
        {
            if (w.ByHid.TryGetValue(tid, out var tEnt) && !string.IsNullOrEmpty(tEnt.Filter))
            {
                var ft = ResolveFilterTeamStrict(tEnt.Filter, w);
                if (ft.HasValue) return ft.Value;
            }
        }

        foreach (var c in weap.Conns.Where(x => x.Output.Equals("OnPlayerPickup", StringComparison.OrdinalIgnoreCase)))
        {
            if (c.Input.Equals("SetDamageFilter", StringComparison.OrdinalIgnoreCase) && c.Param.Contains("nozombie", StringComparison.OrdinalIgnoreCase))
                return 3;
            if (c.Target.Contains("_ct", StringComparison.OrdinalIgnoreCase) && c.Target.Contains("equip", StringComparison.OrdinalIgnoreCase))
                return 3;
            if (c.Input.Equals("Command", StringComparison.OrdinalIgnoreCase) && c.Param.Contains("say", StringComparison.OrdinalIgnoreCase))
            {
                var pl = c.Param.ToLowerInvariant();
                if (pl.Contains("zombie has picked") || pl.Contains("a zombie ") || pl.Contains("僵尸拾取") || pl.Contains("僵尸获得")) return 2;
                if (pl.Contains("human has picked") || pl.Contains("人类拾取") || pl.Contains("人类获得")) return 3;
            }
        }

        var nm = weap.Name.ToLowerInvariant();
        if (Regex.IsMatch(nm, @"(^|_)(zm|z|zombie|zmitem)(_|$)|zombie|zm_|_zm")) return 2;
        if (Regex.IsMatch(nm, @"(^|_)(hm|human|h_item|human_|ct)(_|$)|human")) return 3;

        foreach (var tid in triggers)
        {
            if (w.ByHid.TryGetValue(tid, out var tEnt) && !string.IsNullOrEmpty(tEnt.Filter))
            {
                var fl = tEnt.Filter.ToLowerInvariant();
                var fEnt = w.FindByName(tEnt.Filter, tEnt.Lump).FirstOrDefault();
                if (fEnt is null || !IsNegated(fEnt))
                {
                    if (fl.Contains("zombie") || fl.Contains("zm") || fl is "t_filter" or "t") return 2;
                    if (fl.Contains("human") || fl is "ct_filter" or "ct") return 3;
                }
            }
        }

        return slot == 2 ? 2 : 3;
    }

    private static (int Mode, int? Cooldown, int? MaxUses, string? Container) AnalyzeAbilityChain(
        Ent root, string startOutput, string abType, MapWorld w, HashSet<string> globallyUnlocked)
    {
        var lockEvents = new List<(string Target, float Delay)>();
        var unlockEvents = new List<(string Target, float Delay)>();
        var killSelfOrBtn = false;
        var callsScript = false;
        var compareLocksNoReset = false;
        var rootLimit1 = false;

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(Ent Ent, string? FilterOut, int Depth)>();
        var rootBase = StripSuffix(root.Name);
        var gateTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootBase };
        var touchedCounters = new List<(Ent Counter, string Op, float Val)>();
        var compareResets = new List<float>();

        queue.Enqueue((root, startOutput, 0));
        visited.Add(root.Hid + ":" + startOutput);

        float.TryParse(root.Prop("wait"), NumberStyles.Float, CultureInfo.InvariantCulture, out var nativeWait);

        while (queue.Count > 0)
        {
            var (cur, fOut, depth) = queue.Dequeue();
            if (depth > 6) continue;

            var curBase = StripSuffix(cur.Name);
            foreach (var c in cur.Conns)
            {
                if (fOut is not null && !c.Output.Equals(fOut, StringComparison.OrdinalIgnoreCase)) continue;

                if (depth == 0 && c.Limit == 1 && (c.Input.Equals("Trigger", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("TestActivator", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("ForceSpawn", StringComparison.OrdinalIgnoreCase)))
                {
                    rootLimit1 = true;
                }

                if (c.Input.Contains("RunScript", StringComparison.OrdinalIgnoreCase))
                {
                    callsScript = true;
                    if (depth == 0 && visited.Add(cur.Hid + ":OnUser1"))
                    {
                        queue.Enqueue((cur, "OnUser1", depth + 1));
                    }
                }

                var tgtName = c.Target == "!self" ? cur.Name : c.Target;
                var tgtBase = StripSuffix(tgtName);
                var inp = c.Input;

                var isGate = tgtBase.Equals(rootBase, StringComparison.OrdinalIgnoreCase) || gateTargets.Contains(tgtBase);
                if (isGate)
                {
                    if (inp.Equals("Lock", StringComparison.OrdinalIgnoreCase) || inp.Equals("Disable", StringComparison.OrdinalIgnoreCase))
                        lockEvents.Add((tgtBase, c.Delay));
                    else if ((inp.Equals("Unlock", StringComparison.OrdinalIgnoreCase) || inp.Equals("Enable", StringComparison.OrdinalIgnoreCase)) && c.Delay >= 0.5f)
                        unlockEvents.Add((tgtBase, c.Delay));
                    else if ((inp.Equals("Kill", StringComparison.OrdinalIgnoreCase) || inp.Equals("KillHierarchy", StringComparison.OrdinalIgnoreCase)) && c.Delay <= 5f)
                        killSelfOrBtn = true;
                }

                if (cur.Cls == "logic_compare" && (c.Target == "!self" || tgtBase.Equals(curBase, StringComparison.OrdinalIgnoreCase)) && inp.Equals("SetCompareValue", StringComparison.OrdinalIgnoreCase))
                {
                    if (c.Delay >= 1f) compareResets.Add(c.Delay);
                    else compareLocksNoReset = true;
                }

                if (c.Target == "!self" || c.Target.StartsWith('!')) continue;

                if (inp is "Press" or "PressIn" or "PressOut" or "Use")
                {
                    foreach (var nx in w.FindByName(tgtName, cur.Lump))
                    {
                        if (nx.Cls is not ("func_button" or "func_rot_button")) continue;
                        gateTargets.Add(StripSuffix(nx.Name));
                        if (visited.Add(nx.Hid + ":OnPressed")) queue.Enqueue((nx, "OnPressed", depth + 1));
                    }
                }
                else if (inp.Equals("TestActivator", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var nx in w.FindByName(tgtName, cur.Lump))
                    {
                        if (!nx.Cls.StartsWith("filter_", StringComparison.OrdinalIgnoreCase)) continue;
                        gateTargets.Add(StripSuffix(nx.Name));
                        if (visited.Add(nx.Hid + ":OnPass")) queue.Enqueue((nx, "OnPass", depth + 1));
                    }
                }
                else if (inp.Equals("Trigger", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var nx in w.FindByName(tgtName, cur.Lump))
                    {
                        if (nx.Cls != "logic_relay") continue;
                        gateTargets.Add(StripSuffix(nx.Name));
                        if (visited.Add(nx.Hid + ":OnTrigger")) queue.Enqueue((nx, "OnTrigger", depth + 1));
                    }
                }
                else if (inp.Equals("Compare", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var nx in w.FindByName(tgtName, cur.Lump))
                    {
                        if (nx.Cls != "logic_compare") continue;
                        gateTargets.Add(StripSuffix(nx.Name));
                        if (visited.Add(nx.Hid + ":OnEqualTo")) queue.Enqueue((nx, "OnEqualTo", depth + 1));
                    }
                }
                else if (inp.Equals("Test", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var nx in w.FindByName(tgtName, cur.Lump))
                    {
                        if (nx.Cls != "logic_branch") continue;
                        gateTargets.Add(StripSuffix(nx.Name));
                        if (visited.Add(nx.Hid + ":OnTrue")) queue.Enqueue((nx, "OnTrue", depth + 1));
                        if (visited.Add(nx.Hid + ":OnFalse")) queue.Enqueue((nx, "OnFalse", depth + 1));
                    }
                }
                else if (inp.StartsWith("FireUser", StringComparison.OrdinalIgnoreCase) && inp.Length == 9)
                {
                    var onU = "OnUser" + inp[8];
                    foreach (var nx in w.FindByName(tgtName, cur.Lump))
                    {
                        if (nx.Cls is "logic_relay" or "func_button" or "logic_branch" or "logic_case")
                            if (visited.Add(nx.Hid + ":" + onU)) queue.Enqueue((nx, onU, depth + 1));
                    }
                }
                else if (inp is "Add" or "Subtract")
                {
                    float.TryParse(c.Param, NumberStyles.Float, CultureInfo.InvariantCulture, out var v);
                    if (v == 0) v = 1;
                    foreach (var nx in w.FindByName(tgtName, cur.Lump))
                    {
                        if (nx.Cls == "math_counter") touchedCounters.Add((nx, inp, v));
                    }
                }
            }
        }

        int? cd = null;
        var rootUnlocks = unlockEvents.Where(u => u.Target.Equals(rootBase, StringComparison.OrdinalIgnoreCase)).Select(u => u.Delay).ToList();
        if (rootUnlocks.Count > 0) cd = (int)Math.Round(rootUnlocks.Max());
        else if (unlockEvents.Count > 0) cd = (int)Math.Round(unlockEvents.Max(u => u.Delay));
        else if (compareResets.Count > 0) cd = (int)Math.Round(compareResets.Max());
        else if (nativeWait >= 5f && !killSelfOrBtn && lockEvents.Count == 0 && !callsScript) cd = (int)Math.Round(nativeWait);

        int? maxUses = null;
        string? container = null;
        int? forcedMode = null;

        foreach (var (mc, _, step) in touchedCounters.DistinctBy(x => x.Counter.Hid))
        {
            float.TryParse(mc.Prop("min"), NumberStyles.Float, CultureInfo.InvariantCulture, out var mn);
            float.TryParse(mc.Prop("max"), NumberStyles.Float, CultureInfo.InvariantCulture, out var mx);
            float.TryParse(mc.Prop("startvalue"), NumberStyles.Float, CultureInfo.InvariantCulture, out var sv);

            var hitMaxKills = mc.Conns.Any(c => c.Output.Equals("OnHitMax", StringComparison.OrdinalIgnoreCase) &&
                (c.Input.Equals("Kill", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Lock", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Disable", StringComparison.OrdinalIgnoreCase)) &&
                gateTargets.Contains(StripSuffix(c.Target)));
            var hitMinKills = mc.Conns.Any(c => c.Output.Equals("OnHitMin", StringComparison.OrdinalIgnoreCase) &&
                (c.Input.Equals("Kill", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Lock", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Disable", StringComparison.OrdinalIgnoreCase)) &&
                gateTargets.Contains(StripSuffix(c.Target)));
            var hitMaxUnlocks = mc.Conns.Any(c => c.Output.Equals("OnHitMax", StringComparison.OrdinalIgnoreCase) &&
                (c.Input.Equals("Unlock", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Enable", StringComparison.OrdinalIgnoreCase)) && c.Delay >= 1f);
            var hitMinUnlocks = mc.Conns.Any(c => c.Output.Equals("OnHitMin", StringComparison.OrdinalIgnoreCase) &&
                (c.Input.Equals("Unlock", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Enable", StringComparison.OrdinalIgnoreCase)) && c.Delay >= 1f);

            if (hitMaxKills && hitMaxUnlocks && mx <= 50)
            {
                var uDel = mc.Conns.Where(c => c.Output.Equals("OnHitMax", StringComparison.OrdinalIgnoreCase) && (c.Input.Equals("Unlock", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Enable", StringComparison.OrdinalIgnoreCase))).Max(c => c.Delay);
                maxUses = Math.Max(1, (int)Math.Round((mx - sv) / Math.Max(1f, step)));
                cd = (int)Math.Round(uDel);
                forcedMode = 5;
                break;
            }

            if (hitMinKills && hitMinUnlocks && sv <= 50)
            {
                var uDel = mc.Conns.Where(c => c.Output.Equals("OnHitMin", StringComparison.OrdinalIgnoreCase) && (c.Input.Equals("Unlock", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Enable", StringComparison.OrdinalIgnoreCase))).Max(c => c.Delay);
                maxUses = Math.Max(1, (int)Math.Round((sv - mn) / Math.Max(1f, step)));
                cd = (int)Math.Round(uDel);
                forcedMode = 5;
                break;
            }

            if (hitMaxKills && mx > sv && mx <= 30)
            {
                maxUses = Math.Max(1, (int)Math.Round((mx - sv) / Math.Max(1f, step)));
                break;
            }

            if (hitMinKills && sv > mn)
            {
                if (abType == "button" && (sv >= 15 || mx >= 50))
                {
                    container = mc.Hid;
                    forcedMode = 6;
                    break;
                }
                if (sv - mn <= 30)
                {
                    maxUses = Math.Max(1, (int)Math.Round((sv - mn) / Math.Max(1f, step)));
                    break;
                }
            }
        }

        if (abType == "button" && container is null && !maxUses.HasValue && !cd.HasValue)
        {
            foreach (var mc in w.Entities.Where(e => e.Cls == "math_counter" && !string.IsNullOrEmpty(e.Hid) && (e.Lump.Equals(root.Lump, StringComparison.OrdinalIgnoreCase) || e.Conns.Any(c => gateTargets.Contains(StripSuffix(c.Target))))))
            {
                float.TryParse(mc.Prop("min"), NumberStyles.Float, CultureInfo.InvariantCulture, out var mn);
                float.TryParse(mc.Prop("max"), NumberStyles.Float, CultureInfo.InvariantCulture, out var mx);
                float.TryParse(mc.Prop("startvalue"), NumberStyles.Float, CultureInfo.InvariantCulture, out var sv);

                var hMin = mc.Conns.Any(c => c.Output.Equals("OnHitMin", StringComparison.OrdinalIgnoreCase) && gateTargets.Contains(StripSuffix(c.Target)) && c.Input.Equals("Kill", StringComparison.OrdinalIgnoreCase));
                var hMax = mc.Conns.Any(c => c.Output.Equals("OnHitMax", StringComparison.OrdinalIgnoreCase) && gateTargets.Contains(StripSuffix(c.Target)) && c.Input.Equals("Kill", StringComparison.OrdinalIgnoreCase));
                if (hMin) { container = mc.Hid; forcedMode = 6; break; }
                if (hMax && mx >= 20) { container = mc.Hid; forcedMode = 7; break; }
                if (mc.Lump.Equals(root.Lump, StringComparison.OrdinalIgnoreCase) && !root.Lump.Equals("default_ents", StringComparison.OrdinalIgnoreCase)
                    && mc.Conns.Any(c => c.Output.Equals("OutValue", StringComparison.OrdinalIgnoreCase) && c.Input.Equals("InValue", StringComparison.OrdinalIgnoreCase)))
                {
                    container = mc.Hid;
                    forcedMode = (sv >= mx && mx > mn) ? 6 : 8;
                    break;
                }
            }
        }

        if (forcedMode.HasValue)
        {
            return forcedMode.Value is 6 or 7 or 8
                ? (forcedMode.Value, null, null, container)
                : (forcedMode.Value, cd, maxUses, null);
        }

        var anyLockedGloballyUnlocked = lockEvents.Any(le => globallyUnlocked.Contains(le.Target));
        var trueLockNoUnlock = ((lockEvents.Count > 0 && !anyLockedGloballyUnlocked && !callsScript) || compareLocksNoReset) && !cd.HasValue;
        if (!maxUses.HasValue && (killSelfOrBtn || trueLockNoUnlock || rootLimit1))
        {
            maxUses = 1;
        }

        if (cd.HasValue && maxUses.HasValue) return (4, cd, maxUses, null);
        if (cd.HasValue) return (2, cd, null, null);
        if (maxUses.HasValue) return (3, null, maxUses, null);
        return (1, null, null, null);
    }

    // ==================== VPK CROSS-AUDIT ====================

    private static void AuditItemsAgainstWorld(IReadOnlyList<EntWatchItemRow> items, MapWorld w, List<EntWatchIssue> issues, bool includePrimaryWeapons)
    {
        var configuredWids = new HashSet<string>(items.Select(x => x.WeaponId.Trim()), StringComparer.Ordinal);
        var seenUnreg = new HashSet<string>(StringComparer.Ordinal);

        foreach (var e in w.Entities)
        {
            if (string.IsNullOrEmpty(e.Hid) || !seenUnreg.Add(e.Hid)) continue;
            var sl = WeaponSlot(e.Cls);
            if (sl < 0 || (!includePrimaryWeapons && sl == 0) || configuredWids.Contains(e.Hid)) continue;
            var isSub = !e.Lump.Equals("default_ents", StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(e.Name) && (e.Conns.Count > 0 || isSub))
            {
                issues.Add(new EntWatchIssue("P1", "LUMP_UNREG_WEAPON", $"{e.Name} ({e.Hid})", $"地图中存在未登记武器 {e.Cls} (slot={sl}, lump={e.Lump})，未配置将无法拾取"));
            }
        }

        foreach (var g in items)
        {
            var wid = g.WeaponId.Trim();
            var subj = $"{g.Name} ({wid})";
            if (!w.ByHid.TryGetValue(wid, out var wEnt))
            {
                issues.Add(new EntWatchIssue("P0", "LUMP_WEAPON_MISSING", subj, $"weaponId '{wid}' 在当前 VPK 中不存在（地图可能已更新）"));
                continue;
            }

            var expectedSlot = WeaponSlot(wEnt.Cls);
            if (expectedSlot < 0)
            {
                issues.Add(new EntWatchIssue("P0", "LUMP_NOT_WEAPON", subj, $"weaponId '{wid}' 指向非武器实体 {wEnt.Cls} '{wEnt.Name}'"));
                continue;
            }

            if (expectedSlot != g.Slot)
            {
                issues.Add(new EntWatchIssue("P0", "LUMP_SLOT_MISMATCH", subj, $"实体为 {wEnt.Cls}（应为 slot={expectedSlot}），当前配置 slot={g.Slot}"));
            }

            if (g.Count > 1 && wEnt.Lump.Equals("default_ents", StringComparison.OrdinalIgnoreCase))
            {
                var hasSubCopy = w.Entities.Any(e => e.Hid == wid && !e.Lump.Equals("default_ents", StringComparison.OrdinalIgnoreCase));
                if (!hasSubCopy)
                {
                    issues.Add(new EntWatchIssue("P0", "LUMP_STATIC_COUNT_GT1", subj, $"静态放置于 default_ents 的武器设了 count={g.Count}（仅模板生成的武器可 > 1）"));
                }
            }

            foreach (var tid in ParseIdList(g.Triggers))
            {
                if (!w.ByHid.TryGetValue(tid, out var tEnt))
                {
                    issues.Add(new EntWatchIssue("P0", "LUMP_TRIGGER_MISSING", subj, $"triggers 中的 '{tid}' 在当前 VPK 中不存在"));
                }
                else if (!tEnt.Cls.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new EntWatchIssue("P0", "LUMP_TRIGGER_BAD_CLASS", subj, $"triggers '{tid}' 是 {tEnt.Cls} '{tEnt.Name}'，并非 trigger_* 实体"));
                }
                else
                {
                    var ft = ResolveFilterTeamStrict(tEnt.Filter, w);
                    if (ft.HasValue && ft.Value != g.Team)
                    {
                        issues.Add(new EntWatchIssue("P1", "LUMP_TEAM_CONFLICT", subj, $"配置 team={g.Team}，但触发器 {tid}('{tEnt.Name}') 的过滤器 '{tEnt.Filter}' 解析为 team={ft.Value}（可能配反或错填了效果触发器）"));
                    }
                }
            }

            foreach (var ab in g.Abilities)
            {
                var ahid = ab.HammerId.Trim();
                var asubj = $"{subj} [{ab.Type}:{ahid}]";
                if (!w.ByHid.TryGetValue(ahid, out var aEnt))
                {
                    issues.Add(new EntWatchIssue("P0", "LUMP_AB_MISSING", asubj, $"技能 hammerId '{ahid}' 在当前 VPK 中不存在"));
                    continue;
                }

                if (ab.Type == "button")
                {
                    if (aEnt.Cls is not ("func_button" or "func_rot_button" or "func_physbox" or "momentary_rot_button"))
                    {
                        issues.Add(new EntWatchIssue("P0", "LUMP_BTN_BAD_CLASS", asubj, $"button 指向了 {aEnt.Cls} '{aEnt.Name}'"));
                    }
                    else
                    {
                        var parented = IsParentedTo(aEnt, wEnt, w);
                        var sameBatchGt1 = g.Count > 1 && !wEnt.Lump.Equals("default_ents", StringComparison.OrdinalIgnoreCase) && wEnt.Lump.Equals(aEnt.Lump, StringComparison.OrdinalIgnoreCase);
                        var hasMeasure = !string.IsNullOrWhiteSpace(ab.Measure) && w.ByHid.TryGetValue(ab.Measure.Trim(), out var me) && me.Cls == "logic_measure_movement";
                        var dynParented = w.Entities.Any(e => e.Conns.Any(c => SameEntityName(c.Target, aEnt.Name) && c.Input.Equals("SetParent", StringComparison.OrdinalIgnoreCase)));
                        if (!parented && !sameBatchGt1 && !hasMeasure && !dynParented)
                        {
                            issues.Add(new EntWatchIssue("P0", "LUMP_BTN_UNPARENTED", asubj, $"按钮 '{aEnt.Name}' 未 parent 到武器 '{wEnt.Name}' 且未填写有效 measure"));
                        }
                    }
                }
                else if (ab.Type == "game_ui" && !(aEnt.Cls == "logic_case" && aEnt.Vscripts.Equals("game_ui", StringComparison.OrdinalIgnoreCase)))
                {
                    issues.Add(new EntWatchIssue("P0", "LUMP_GAMEUI_BAD_CLASS", asubj, $"game_ui 指向了 {aEnt.Cls} (vscripts='{aEnt.Vscripts}')"));
                }
                else if (ab.Type == "relay" && aEnt.Cls != "logic_relay")
                {
                    issues.Add(new EntWatchIssue("P0", "LUMP_RELAY_BAD_CLASS", asubj, $"relay 指向了 {aEnt.Cls}"));
                }

                if (!string.IsNullOrWhiteSpace(ab.Measure))
                {
                    var mid = ab.Measure.Trim();
                    if (!w.ByHid.TryGetValue(mid, out var mEnt) || mEnt.Cls != "logic_measure_movement")
                        issues.Add(new EntWatchIssue("P0", "LUMP_MEASURE_INVALID", asubj, $"measure '{mid}' 不是 logic_measure_movement"));
                }

                if (!string.IsNullOrWhiteSpace(ab.Container))
                {
                    var cid = ab.Container.Trim();
                    if (!w.ByHid.TryGetValue(cid, out var cEnt) || cEnt.Cls != "math_counter")
                        issues.Add(new EntWatchIssue("P0", "LUMP_CONTAINER_INVALID", asubj, $"container '{cid}' 不是 math_counter"));
                }
            }
        }
    }

    // ==================== HELPERS ====================

    private static (string Name, string ShortName) GuessDisplayName(Ent weap, int team)
    {
        var raw = StripSuffix(weap.Name);
        var clean = Regex.Replace(raw, @"^(weapon_|item_|wep_|zm_|z_)+", string.Empty, RegexOptions.IgnoreCase);
        clean = Regex.Replace(clean, @"(_weapon|_knife|_elite|_glock|_deagle|_p250|_gun|_holder|_item|_wep)+$", string.Empty, RegexOptions.IgnoreCase).Trim('_', '-', ' ');

        var lower = (clean + " " + raw).ToLowerInvariant();
        foreach (var (pat, zhName, zhShort) in CommonItemNames)
        {
            if (lower.Contains(pat, StringComparison.Ordinal))
            {
                var full = team == 2 ? $"[ZM]{zhName}" : zhName;
                return (full, zhShort);
            }
        }

        if (string.IsNullOrWhiteSpace(clean)) clean = weap.Cls.Replace("weapon_", string.Empty, StringComparison.OrdinalIgnoreCase);
        var display = team == 2 && !clean.StartsWith("[ZM]", StringComparison.OrdinalIgnoreCase) ? $"[ZM]{clean}" : clean;
        var shortN = clean.Length <= 4 ? clean : clean[..4];
        return (display, shortN);
    }

    private static bool HasSelfLockOrKill(Ent rel)
    {
        bool dis = false, en = false, kill = false;
        foreach (var c in rel.Conns)
        {
            if (!c.Output.Equals("OnTrigger", StringComparison.OrdinalIgnoreCase)) continue;
            var isSelf = c.Target == "!self" || SameEntityName(c.Target, rel.Name);
            if (!isSelf) continue;
            if (c.Input.Equals("Disable", StringComparison.OrdinalIgnoreCase)) dis = true;
            if (c.Input.Equals("Enable", StringComparison.OrdinalIgnoreCase) && c.Delay >= 1f) en = true;
            if (c.Input.Equals("Kill", StringComparison.OrdinalIgnoreCase)) kill = true;
        }
        return (dis && en) || kill;
    }

    private static bool IsParentedTo(Ent child, Ent weapon, MapWorld w)
    {
        if (string.IsNullOrEmpty(weapon.Name)) return false;
        var cur = child;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var d = 0; d < 6; d++)
        {
            if (string.IsNullOrEmpty(cur.Parent)) return false;
            if (SameEntityName(cur.Parent, weapon.Name)) return true;
            if (!seen.Add(cur.Parent)) return false;
            var next = w.FindByName(cur.Parent, cur.Lump).FirstOrDefault();
            if (next is null) return false;
            cur = next;
        }
        return false;
    }

    private static bool IsNegated(Ent f)
    {
        var v = f.Prop("negated").Trim();
        return v is "1" or "true" or "True" || v.StartsWith("Disallow", StringComparison.OrdinalIgnoreCase);
    }

    private static int? ResolveFilterTeamStrict(string filterName, MapWorld w, int depth = 0)
    {
        if (string.IsNullOrEmpty(filterName) || depth > 6) return null;
        foreach (var f in w.FindByName(filterName, null))
        {
            var neg = IsNegated(f);
            if (f.Cls == "filter_activator_team")
            {
                if (int.TryParse(f.Prop("filterteam"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) && t is 2 or 3)
                    return neg ? (t == 2 ? 3 : 2) : t;
            }
            else if (f.Cls == "filter_multi")
            {
                var subTeams = new List<int>();
                for (var i = 1; i <= 16; i++)
                {
                    var key = i < 10 ? $"filter0{i}" : $"filter{i}";
                    var sf = CleanName(f.Prop(key));
                    if (string.IsNullOrEmpty(sf)) continue;
                    var st = ResolveFilterTeamStrict(sf, w, depth + 1);
                    if (st.HasValue) subTeams.Add(st.Value);
                }
                if (subTeams.Count > 0 && subTeams.Distinct().Count() == 1)
                {
                    var t = subTeams[0];
                    return neg ? (t == 2 ? 3 : 2) : t;
                }
            }
        }
        return null;
    }

    private static int WeaponSlot(string cls) => cls switch
    {
        "weapon_knife" or "weapon_knife_t" or "weapon_bayonet" => 2,
        "weapon_c4" => 4,
        "weapon_elite" or "weapon_deagle" or "weapon_p250" or "weapon_glock" or "weapon_tec9"
            or "weapon_usp_silencer" or "weapon_fiveseven" or "weapon_revolver" or "weapon_cz75a" or "weapon_hkp2000" => 1,
        "weapon_ak47" or "weapon_m4a1" or "weapon_m4a1_silencer" or "weapon_awp" or "weapon_aug" or "weapon_sg556"
            or "weapon_famas" or "weapon_galilar" or "weapon_ssg08" or "weapon_scar20" or "weapon_g3sg1"
            or "weapon_mp5sd" or "weapon_mp7" or "weapon_mp9" or "weapon_mac10" or "weapon_ump45" or "weapon_p90" or "weapon_bizon"
            or "weapon_nova" or "weapon_xm1014" or "weapon_sawedoff" or "weapon_mag7" or "weapon_m249" or "weapon_negev" => 0,
        _ => -1,
    };

    private static string NormalizeHeader(string? existingHeader)
    {
        if (string.IsNullOrWhiteSpace(existingHeader)) return DefaultHeader();
        var norm = existingHeader.Replace("\r\n", "\n").TrimEnd('\n');
        var lines = norm.Split('\n').ToList();
        if (lines.Count < 2 || lines[1] != VersionLine)
        {
            return DefaultHeader();
        }
        return norm + "\n";
    }

    private static List<string> ParseIdList(string? csv)
        => string.IsNullOrWhiteSpace(csv)
            ? []
            : csv.Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
                 .Select(x => x.Trim())
                 .Where(x => x.Length > 0)
                 .Distinct(StringComparer.Ordinal)
                 .ToList();

    private static string JsonStr(string s) => JsonSerializer.Serialize(s, new JsonSerializerOptions
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    private static int FindRootArrayStart(string text)
    {
        var lines = text.Split('\n');
        var offset = 0;
        foreach (var ln in lines)
        {
            var trim = ln.TrimStart(' ', '\t');
            if (trim.StartsWith('[')) return offset;
            offset += ln.Length + 1;
        }
        return text.IndexOf('[');
    }

    private static string StripJsoncComments(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ln in text.Split('\n'))
        {
            bool inStr = false, esc = false;
            for (var k = 0; k < ln.Length; k++)
            {
                var ch = ln[k];
                if (esc) { sb.Append(ch); esc = false; continue; }
                if (ch == '\\' && inStr) { sb.Append(ch); esc = true; continue; }
                if (ch == '"') { inStr = !inStr; sb.Append(ch); continue; }
                if (!inStr && ch == '/' && k + 1 < ln.Length && ln[k + 1] == '/') break;
                sb.Append(ch);
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string ReadStr(JsonElement el, string key)
        => el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? string.Empty) : string.Empty;

    private static int ReadInt(JsonElement el, string key, int fallback)
        => el.TryGetProperty(key, out var v) && v.TryGetInt32(out var i) ? i : fallback;

    private static string ReadOptIntStr(JsonElement el, string key)
        => el.TryGetProperty(key, out var v) && v.TryGetInt32(out var i) ? i.ToString(CultureInfo.InvariantCulture) : string.Empty;

    private static string ReadStringArrayCsv(JsonElement el, string key)
    {
        if (!el.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array) return string.Empty;
        var list = arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? string.Empty).Where(x => x.Length > 0);
        return string.Join(", ", list);
    }

    private static string CleanName(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        var t = s.Trim();
        return t.StartsWith("[PR#]", StringComparison.OrdinalIgnoreCase) ? t[5..] : t;
    }

    private static string StripSuffix(string s)
    {
        var i = s.IndexOf('&');
        return (i > 0 && TemplateSuffixRegex.IsMatch(s[i..])) ? s[..i] : s;
    }

    private static bool SameEntityName(string a, string b)
        => !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b)
           && (a.Equals(b, StringComparison.OrdinalIgnoreCase) || StripSuffix(a).Equals(StripSuffix(b), StringComparison.OrdinalIgnoreCase));

    private static (double X, double Y, double Z)? ParseVec(string s)
    {
        var p = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length != 3) return null;
        if (double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
            && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
            && double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
        {
            return (x, y, z);
        }
        return null;
    }

    private static double Dist((double X, double Y, double Z) a, (double X, double Y, double Z) b)
        => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));
}
