using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ValvePak;
using ValveResourceFormat;
using ValveResourceFormat.ResourceTypes;

namespace VpkToConfigs.Core;

internal sealed record BossAuditIssue(string Severity, string Subject, string Problem, string Suggestion);

internal sealed class BossExtractionResult
{
    public required string MapName { get; init; }
    public required int EntityCount { get; init; }
    public required BossConfigData Config { get; init; }
    public required bool HasPointScript { get; init; }
    public required IReadOnlyDictionary<string, string> EntityHammerIds { get; init; }
}

internal sealed class BossAuditResult
{
    public required string MapName { get; init; }
    public required int EntityCount { get; init; }
    public required bool HasPointScript { get; init; }
    public required List<BossAuditIssue> Issues { get; init; }
}

/// <summary>
/// V3 CS2 ZE BossHP entity graph extractor and config auditor.
/// Rule priority: when both a genuine backup counter and a mass trigger exist, strictly prefer backup + counter (+ reverse);
/// otherwise (relay-only BackHP or trigger-refill bosses), use mass + counter (+ reverse).
/// </summary>
internal static class BossExtractor
{
    private static readonly Regex TemplateSuffixRegex = new(@"&\d+$", RegexOptions.Compiled);
    private static readonly Regex EnemyCoreRegex = new(@"enemy\d+_core", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record Conn(string Output, string Target, string Input, string Param, float Delay);

    private sealed record Ent(
        string ClassName,
        string Name,
        string HammerId,
        int Health,
        double Min,
        double Max,
        double Start,
        string Model,
        string ParentName,
        bool IsFromSubLump,
        List<string> TemplateTargets,
        List<Conn> Connections);

    private sealed record HitEdge(string HitboxName, string ClassName, bool HasModel, string Output, string Input, double Damage);

    private sealed class IterHitInfo
    {
        public List<HitEdge> HitEdges { get; } = [];
        public int SubHits { get; set; }
        public int AddHits { get; set; }
    }

    private sealed class EmptyEffects
    {
        public bool DirectRefillToIter { get; set; }
        public bool SelfClampMaxRefill { get; set; }
        public bool TriggersPlayerZoneCount { get; set; }
        public HashSet<string> EnabledHpTriggers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> GetValueCounters { get; } = [];
        public List<(string Target, string Input)> DirectCounterOps { get; } = [];
    }

    private sealed class OnGetValueEffects
    {
        public bool WritesBackToIter { get; set; }
        public List<string> SelfCounterOps { get; } = [];
        public List<(string Target, string Input)> OtherCounterOps { get; } = [];
        public HashSet<string> EnabledHpTriggers { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public static BossExtractionResult ExtractFromVpk(string outerVpkPath, string? targetMapName = null, Action<string>? log = null)
    {
        var (resolvedMap, entities) = LoadEntitiesFromVpk(outerVpkPath, targetMapName, log);
        SynthesizeAddOutputs(entities);

        var hasPointScript = entities.Any(e =>
            e.ClassName.Equals("point_script", StringComparison.OrdinalIgnoreCase)
            || e.ClassName.Equals("logic_script", StringComparison.OrdinalIgnoreCase));

        var config = AnalyzeEntities(entities);

        var hammerMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entities)
        {
            if (!string.IsNullOrWhiteSpace(e.Name) && !string.IsNullOrWhiteSpace(e.HammerId) && !hammerMap.ContainsKey(e.Name))
            {
                hammerMap[e.Name] = e.HammerId;
            }
        }

        return new BossExtractionResult
        {
            MapName = resolvedMap,
            EntityCount = entities.Count,
            Config = config,
            HasPointScript = hasPointScript,
            EntityHammerIds = hammerMap,
        };
    }

    public static BossAuditResult AuditConfigAgainstVpk(BossConfigData cfg, string outerVpkPath, string? targetMapName = null, Action<string>? log = null)
    {
        var (resolvedMap, entities) = LoadEntitiesFromVpk(outerVpkPath, targetMapName, log);
        SynthesizeAddOutputs(entities);

        var hasPointScript = entities.Any(e =>
            e.ClassName.Equals("point_script", StringComparison.OrdinalIgnoreCase)
            || e.ClassName.Equals("logic_script", StringComparison.OrdinalIgnoreCase));

        var issues = AuditEntities(cfg, entities);
        return new BossAuditResult
        {
            MapName = resolvedMap,
            EntityCount = entities.Count,
            HasPointScript = hasPointScript,
            Issues = issues,
        };
    }

    public static string? LookupHammerId(string outerVpkPath, string entityName, string? targetMapName = null)
    {
        if (string.IsNullOrWhiteSpace(entityName)) return null;
        var (_, entities) = LoadEntitiesFromVpk(outerVpkPath, targetMapName, null);
        return entities.FirstOrDefault(e => Eq(e.Name, entityName) && !string.IsNullOrWhiteSpace(e.HammerId))?.HammerId;
    }

    // ==================== VPK ENTITY LOADER ====================

    private static (string MapName, List<Ent> Entities) LoadEntitiesFromVpk(string outerVpkPath, string? targetMapName, Action<string>? log)
    {
        var entities = new List<Ent>();
        using var outer = new Package();
        outer.Read(outerVpkPath);

        var mapEntries = (outer.Entries ?? [])
            .Where(kv => kv.Key.Equals("vpk", StringComparison.OrdinalIgnoreCase))
            .SelectMany(kv => kv.Value)
            .ToList();

        if (mapEntries.Count == 0)
        {
            return (targetMapName ?? Path.GetFileNameWithoutExtension(outerVpkPath), entities);
        }

        PackageEntry? chosen = null;
        if (!string.IsNullOrWhiteSpace(targetMapName))
        {
            chosen = mapEntries.FirstOrDefault(e => e.FileName.Equals(targetMapName, StringComparison.OrdinalIgnoreCase));
        }

        chosen ??= mapEntries
            .OrderByDescending(e => !e.FileName.EndsWith("_skybox", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(e => e.TotalLength)
            .First();

        log?.Invoke($"读取 Boss 实体包: {chosen.FileName} ...");
        outer.ReadEntry(chosen, out var mapBytes);

        using var ms = new MemoryStream(mapBytes);
        using var vpk = new Package();
        vpk.SetFileName("map.vpk");
        vpk.Read(ms);

        foreach (var (ext, entries) in vpk.Entries ?? [])
        {
            if (!ext.Equals("vents_c", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var vent in entries)
            {
                try
                {
                    var isSubLump = !vent.FileName.Contains("default_ents", StringComparison.OrdinalIgnoreCase);
                    vpk.ReadEntry(vent, out var vb);
                    using var s = new MemoryStream(vb);
                    using var res = new Resource();
                    res.FileName = $"{vent.FileName}.{vent.TypeName}";
                    res.Read(s);
                    if (res.DataBlock is not EntityLump lump) continue;

                    foreach (var e in lump.GetEntities())
                    {
                        var cls = e.GetStringProperty("classname") ?? string.Empty;
                        var name = CleanTargetName(e.GetStringProperty("targetname"));
                        var hid = e.GetStringProperty("hammeruniqueid") ?? string.Empty;
                        int.TryParse(e.GetStringProperty("health"), NumberStyles.Any, CultureInfo.InvariantCulture, out var hp);
                        double.TryParse(e.GetStringProperty("min"), NumberStyles.Any, CultureInfo.InvariantCulture, out var min);
                        double.TryParse(e.GetStringProperty("max"), NumberStyles.Any, CultureInfo.InvariantCulture, out var max);
                        double.TryParse(e.GetStringProperty("startvalue"), NumberStyles.Any, CultureInfo.InvariantCulture, out var start);
                        var model = e.GetStringProperty("model") ?? string.Empty;
                        var parent = CleanTargetName(e.GetStringProperty("parentname"));

                        var templates = new List<string>();
                        for (var i = 1; i <= 16; i++)
                        {
                            var tv = e.GetStringProperty($"template{i:D2}");
                            if (!string.IsNullOrWhiteSpace(tv))
                            {
                                var ct = CleanTargetName(tv);
                                if (!string.IsNullOrWhiteSpace(ct)) templates.Add(ct);
                            }
                        }

                        var conns = new List<Conn>();
                        foreach (var c in e.Connections ?? [])
                        {
                            conns.Add(new Conn(
                                c.OutputName ?? string.Empty,
                                CleanTargetName(c.TargetName),
                                c.InputName ?? string.Empty,
                                CleanParam(c.OverrideParam),
                                c.Delay));
                        }

                        entities.Add(new Ent(cls, name, hid, hp, min, max, start, model, parent, isSubLump, templates, conns));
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

    private static void SynthesizeAddOutputs(List<Ent> entities)
    {
        var byName = entities
            .Where(e => !string.IsNullOrWhiteSpace(e.Name))
            .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var added = new List<(Ent TargetEnt, Conn Conn)>();
        foreach (var e in entities)
        {
            foreach (var c in e.Connections)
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

                var dynTarget = CleanTargetName(parts[0]);
                var dynInput = parts[1].Trim();
                var dynParam = parts.Length > 2 ? CleanParam(parts[2]) : string.Empty;
                float dynDelay = 0;
                if (parts.Length > 3) float.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out dynDelay);

                var synth = new Conn(outName, dynTarget, dynInput, dynParam, dynDelay);
                if (c.Target.Equals("!self", StringComparison.OrdinalIgnoreCase))
                {
                    added.Add((e, synth));
                }
                else if (byName.TryGetValue(c.Target, out var tlist))
                {
                    foreach (var te in tlist) added.Add((te, synth));
                }
            }
        }

        foreach (var (te, sc) in added) te.Connections.Add(sc);
    }

    // ==================== V3 GRAPH EXTRACTOR ====================

    private static BossConfigData AnalyzeEntities(List<Ent> entities)
    {
        var result = new BossConfigData();

        var byName = entities
            .Where(e => !string.IsNullOrWhiteSpace(e.Name))
            .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var countersByName = entities
            .Where(e => e.ClassName.Equals("math_counter", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(e.Name))
            .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var incomingByTarget = new Dictionary<string, List<(Ent Src, Conn Conn)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entities)
        {
            foreach (var c in e.Connections)
            {
                if (string.IsNullOrWhiteSpace(c.Target)) continue;
                if (!incomingByTarget.TryGetValue(c.Target, out var list))
                {
                    list = [];
                    incomingByTarget[c.Target] = list;
                }
                list.Add((e, c));
            }
        }

        // Static Proxy detection
        if (entities.Any(e => e.Connections.Any(c => c.Target.Equals("fys_global_boss_health", StringComparison.OrdinalIgnoreCase))))
        {
            result.Proxy = true;
        }

        // Identify player/zombie items (weapon-attached or item_* templates)
        var weaponNames = new HashSet<string>(
            entities.Where(e => e.ClassName.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(e.Name))
                    .Select(e => e.Name),
            StringComparer.OrdinalIgnoreCase);

        var itemTemplateEntities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pt in entities.Where(x => x.ClassName.Equals("point_template", StringComparison.OrdinalIgnoreCase)))
        {
            if (pt.TemplateTargets.Any(t => weaponNames.Contains(t)))
            {
                foreach (var t in pt.TemplateTargets) itemTemplateEntities.Add(t);
            }
        }

        bool HasWeaponAncestor(Ent e)
        {
            var cur = e.ParentName;
            for (var depth = 0; depth < 5 && !string.IsNullOrWhiteSpace(cur); depth++)
            {
                if (weaponNames.Contains(cur)) return true;
                if (byName.TryGetValue(cur, out var pl)) cur = pl[0].ParentName;
                else break;
            }
            return false;
        }

        bool IsPlayerItemEntity(Ent e)
        {
            if (itemTemplateEntities.Contains(e.Name) || HasWeaponAncestor(e)) return true;
            var low = e.Name.ToLowerInvariant();
            if (low.Contains("boss") || low.Contains("balrog") || low.Contains("nazgul")) return false;
            return low.StartsWith("item_") || low.Contains("_item_") || low.StartsWith("human_item")
                   || low.StartsWith("zm_item") || low.StartsWith("zombie_item")
                   || low.StartsWith("skin_") || low.Contains("_skin_")
                   || low.StartsWith("zspeed");
        }

        // Multi-hop hit-chain discovery
        var iterHits = new Dictionary<string, IterHitInfo>(StringComparer.OrdinalIgnoreCase);
        var hitboxesHittingCounters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RecordCounterHit(Ent hitboxEnt, string counterName, string inputName, string paramStr, string hitOut)
        {
            if (!countersByName.ContainsKey(counterName)) return;
            if (!iterHits.TryGetValue(counterName, out var rec))
            {
                rec = new IterHitInfo();
                iterHits[counterName] = rec;
            }

            double.TryParse(paramStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var rawVal);
            // Handle negative Add(-1) as Subtract(1) and negative Subtract(-1) as Add(1)!
            var effectiveInput = inputName;
            if (rawVal < 0)
            {
                effectiveInput = inputName.Equals("Add", StringComparison.OrdinalIgnoreCase) ? "Subtract" : "Add";
                rawVal = -rawVal;
            }

            var dmg = rawVal <= 0 ? 1.0 : rawVal;
            if (!string.IsNullOrWhiteSpace(hitboxEnt.Name))
            {
                rec.HitEdges.Add(new HitEdge(hitboxEnt.Name, hitboxEnt.ClassName, !string.IsNullOrWhiteSpace(hitboxEnt.Model), hitOut, effectiveInput, dmg));
                hitboxesHittingCounters.Add(hitboxEnt.Name);
            }

            if (effectiveInput.Equals("Subtract", StringComparison.OrdinalIgnoreCase)) rec.SubHits++;
            else if (effectiveInput.Equals("Add", StringComparison.OrdinalIgnoreCase)) rec.AddHits++;
        }

        void TraceHit(Ent hitboxEnt, Ent curEnt, Conn c, string origHitOut, int depth, HashSet<string> visited)
        {
            if (depth > 3) return;
            var tgtName = c.Target.Equals("!self", StringComparison.OrdinalIgnoreCase) ? curEnt.Name : c.Target;
            if (string.IsNullOrWhiteSpace(tgtName)) return;

            if (countersByName.ContainsKey(tgtName)
                && (c.Input.Equals("Subtract", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Add", StringComparison.OrdinalIgnoreCase)))
            {
                RecordCounterHit(hitboxEnt, tgtName, c.Input, c.Param, origHitOut);
                return;
            }

            if (!byName.TryGetValue(tgtName, out var nextEnts)) return;
            foreach (var ne in nextEnts)
            {
                if (!visited.Add($"{ne.ClassName}:{ne.Name}:{c.Input}")) continue;

                if (c.Input.StartsWith("FireUser", StringComparison.OrdinalIgnoreCase) && c.Input.Length == 9)
                {
                    var onUser = "OnUser" + c.Input[8];
                    foreach (var nc in ne.Connections.Where(x => x.Output.Equals(onUser, StringComparison.OrdinalIgnoreCase)))
                        TraceHit(hitboxEnt, ne, nc, origHitOut, depth + 1, visited);
                }
                else if (ne.ClassName.StartsWith("filter_", StringComparison.OrdinalIgnoreCase)
                         && c.Input.Equals("TestActivator", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var nc in ne.Connections.Where(x => x.Output.Equals("OnPass", StringComparison.OrdinalIgnoreCase)))
                        TraceHit(hitboxEnt, ne, nc, origHitOut, depth + 1, visited);
                }
                else if (ne.ClassName.Equals("logic_relay", StringComparison.OrdinalIgnoreCase)
                         && c.Input.Equals("Trigger", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var nc in ne.Connections.Where(x => x.Output.Equals("OnTrigger", StringComparison.OrdinalIgnoreCase)))
                        TraceHit(hitboxEnt, ne, nc, origHitOut, depth + 1, visited);
                }
                else if (ne.ClassName.Equals("logic_branch", StringComparison.OrdinalIgnoreCase)
                         && (c.Input.Equals("Test", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("ToggleTest", StringComparison.OrdinalIgnoreCase)))
                {
                    var onFalseConns = ne.Connections.Where(x => x.Output.Equals("OnFalse", StringComparison.OrdinalIgnoreCase)).ToList();
                    var onTrueConns = ne.Connections.Where(x => x.Output.Equals("OnTrue", StringComparison.OrdinalIgnoreCase)).ToList();
                    var falseSubTargets = new HashSet<string>(
                        onFalseConns.Where(x => x.Input.Equals("Subtract", StringComparison.OrdinalIgnoreCase) && countersByName.ContainsKey(x.Target))
                                    .Select(x => x.Target),
                        StringComparer.OrdinalIgnoreCase);

                    foreach (var nc in onFalseConns)
                        TraceHit(hitboxEnt, ne, nc, origHitOut, depth + 1, visited);
                    foreach (var nc in onTrueConns)
                    {
                        if (nc.Input.Equals("Add", StringComparison.OrdinalIgnoreCase) && falseSubTargets.Contains(nc.Target))
                            continue;
                        TraceHit(hitboxEnt, ne, nc, origHitOut, depth + 1, visited);
                    }
                }
                else if (ne.ClassName.Equals("logic_case", StringComparison.OrdinalIgnoreCase)
                         && (c.Input.Equals("InValue", StringComparison.OrdinalIgnoreCase)
                             || c.Input.Equals("PickRandom", StringComparison.OrdinalIgnoreCase)
                             || c.Input.Equals("PickRandomShuffle", StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var nc in ne.Connections.Where(x => x.Output.StartsWith("OnCase", StringComparison.OrdinalIgnoreCase) || x.Output.Equals("OnDefault", StringComparison.OrdinalIgnoreCase)))
                        TraceHit(hitboxEnt, ne, nc, origHitOut, depth + 1, visited);
                }
            }
        }

        foreach (var e in entities.Where(x => IsDamageableClass(x.ClassName)))
        {
            foreach (var c in e.Connections.Where(c => IsHitOutput(c.Output)))
            {
                TraceHit(e, e, c, c.Output, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }
        }

        // Pre-compute emptyOut reachability for all candidate iterators
        var directTargetFromIterators = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var iterEmptyEffects = new Dictionary<string, EmptyEffects>(StringComparer.OrdinalIgnoreCase);

        foreach (var (iterName, info) in iterHits)
        {
            var iterEnt = countersByName[iterName][0];
            var increase = info.AddHits > info.SubHits;
            var emptyOut = increase ? "OnHitMax" : "OnHitMin";
            var eff = TraceEmptyChain(iterEnt, emptyOut, byName, countersByName);
            iterEmptyEffects[iterName] = eff;

            foreach (var (tgtC, _) in eff.DirectCounterOps)
            {
                if (!directTargetFromIterators.TryGetValue(tgtC, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    directTargetFromIterators[tgtC] = set;
                }
                set.Add(iterName);
            }
        }

        var usedAsSecondary = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rawCounters = new List<(BossCounterRow Row, Ent Ent, bool HasMultiBar)>();

        foreach (var (iterName, info) in iterHits.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var iterEnt = countersByName[iterName][0];
            if (IsPlayerItemEntity(iterEnt)) continue;
            if (info.HitEdges.Count > 0 && info.HitEdges.All(he => byName.TryGetValue(he.HitboxName, out var hl) && hl.All(IsPlayerItemEntity)))
                continue;

            var hasHpAddTrigger = incomingByTarget.TryGetValue(iterName, out var iterIn)
                                  && iterIn.Any(x => (x.Src.ClassName.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase)
                                                      || x.Conn.Input.Equals("Add", StringComparison.OrdinalIgnoreCase)
                                                      || x.Conn.Input.Equals("SetValue", StringComparison.OrdinalIgnoreCase)
                                                      || x.Conn.Input.Equals("SetValueNoFire", StringComparison.OrdinalIgnoreCase))
                                                     && double.TryParse(x.Conn.Param, NumberStyles.Any, CultureInfo.InvariantCulture, out var pv) && pv >= 10);
            if (iterEnt.Max > 0 && iterEnt.Max < 10 && !hasHpAddTrigger && iterEnt.Start < 10)
                continue;

            var increase = info.AddHits > info.SubHits;
            var eff = iterEmptyEffects[iterName];

            string? backupName = null;
            string? counterName = null;
            var reverse = false;
            int? mass = null;
            var preferredMassTriggers = new HashSet<string>(eff.EnabledHpTriggers, StringComparer.OrdinalIgnoreCase);

            // Priority 1: Ranked GetValue targets (prefer real backup writing back to iterator!)
            var rankedGetVal = eff.GetValueCounters
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(gvName =>
                {
                    var be = countersByName[gvName][0];
                    var ge = TraceOnGetValue(be, iterName, byName, countersByName);
                    var tb = IsTrueBackupCounter(be, ge, incomingByTarget);
                    var score = 0;
                    if (ge.WritesBackToIter) score += 200;
                    if (tb) score += 100;
                    if (ge.EnabledHpTriggers.Count > 0) score += 80;
                    if (ge.OtherCounterOps.Count > 0) score += 40;
                    if (ge.SelfCounterOps.Count > 0) score += 30;
                    return (Name: gvName, Eff: ge, IsTrueBackup: tb, Score: score);
                })
                .Where(x => x.Score > 0)
                .OrderByDescending(x => x.Score)
                .ToList();

            if (rankedGetVal.Count > 0)
            {
                var chosen = rankedGetVal[0];
                var getValCandidate = chosen.Name;
                var gvEff = chosen.Eff;
                foreach (var t in gvEff.EnabledHpTriggers) preferredMassTriggers.Add(t);

                if (gvEff.OtherCounterOps.Count > 0)
                {
                    var (cName, cInput) = gvEff.OtherCounterOps[0];
                    counterName = cName;
                    reverse = cInput.Equals("Add", StringComparison.OrdinalIgnoreCase);
                    usedAsSecondary.Add(getValCandidate);
                    usedAsSecondary.Add(cName);

                    if (chosen.IsTrueBackup) backupName = getValCandidate;
                    else mass = InferMassPerPlayer(iterName, increase, preferredMassTriggers, incomingByTarget);
                }
                else if (gvEff.SelfCounterOps.Count > 0)
                {
                    counterName = getValCandidate;
                    reverse = gvEff.SelfCounterOps[0].Equals("Add", StringComparison.OrdinalIgnoreCase);
                    mass = InferMassPerPlayer(iterName, increase, preferredMassTriggers, incomingByTarget);
                    usedAsSecondary.Add(getValCandidate);
                }
                else if (eff.DirectCounterOps.Count > 0)
                {
                    var directChoices = eff.DirectCounterOps
                        .Where(x => !x.Target.Equals(getValCandidate, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(x =>
                        {
                            var ce = countersByName[x.Target][0];
                            var sc = 0;
                            if (ce.Connections.Any(cc => cc.Output.Equals("OnHitMin", StringComparison.OrdinalIgnoreCase) || cc.Output.Equals("OnHitMax", StringComparison.OrdinalIgnoreCase))) sc += 50;
                            if (!x.Target.EndsWith("_par", StringComparison.OrdinalIgnoreCase)) sc += 10;
                            return sc;
                        })
                        .ToList();

                    if (directChoices.Count > 0)
                    {
                        var (cName, cInput) = directChoices[0];
                        counterName = cName;
                        reverse = cInput.Equals("Add", StringComparison.OrdinalIgnoreCase);
                        usedAsSecondary.Add(getValCandidate);
                        usedAsSecondary.Add(cName);

                        if (chosen.IsTrueBackup) backupName = getValCandidate;
                        else mass = InferMassPerPlayer(iterName, increase, preferredMassTriggers, incomingByTarget);
                    }
                }
            }

            // Priority 2: Direct bar counter C (counter.OutValue -> backup.GetValue, SetHitMax + !self.Add(999999), or mass refill)
            if (counterName is null && eff.DirectCounterOps.Count > 0)
            {
                var directChoices = eff.DirectCounterOps
                    .OrderByDescending(x =>
                    {
                        var ce = countersByName[x.Target][0];
                        var sc = 0;
                        if (ce.Connections.Any(cc => cc.Output.Equals("OnHitMin", StringComparison.OrdinalIgnoreCase) || cc.Output.Equals("OnHitMax", StringComparison.OrdinalIgnoreCase))) sc += 50;
                        if (ce.Connections.Any(cc => cc.Output.Equals("OutValue", StringComparison.OrdinalIgnoreCase))) sc += 20;
                        return sc;
                    })
                    .ToList();

                var (cName, cInput) = directChoices[0];
                var cEnt = countersByName[cName][0];
                var sharedAcrossMultipleBosses = directTargetFromIterators.TryGetValue(cName, out var callers) && callers.Count >= 2;

                var cOutToIter = TraceChainForTarget(cEnt, iterName, byName, countersByName);
                foreach (var t in cOutToIter.EnabledHpTriggers) preferredMassTriggers.Add(t);

                // (a) counter.OutValue -> backup.GetValue()
                string? backupViaC = null;
                foreach (var gvName in cOutToIter.GetValueCounters.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (gvName.Equals(iterName, StringComparison.OrdinalIgnoreCase) || gvName.Equals(cName, StringComparison.OrdinalIgnoreCase)) continue;
                    var bEnt = countersByName[gvName][0];
                    var gvEff = TraceOnGetValue(bEnt, iterName, byName, countersByName);
                    if (IsTrueBackupCounter(bEnt, gvEff, incomingByTarget))
                    {
                        backupViaC = gvName;
                        break;
                    }
                }

                // (b) backup.OutValue -> iterator.SetHitMax() + iterator.OnHitMin -> !self.Add(999999)
                string? backupViaSetHitMax = null;
                if (backupViaC is null && (eff.SelfClampMaxRefill || eff.DirectRefillToIter) && incomingByTarget.TryGetValue(iterName, out var incToIter))
                {
                    var setHitMaxSrc = incToIter.FirstOrDefault(x =>
                        x.Src.ClassName.Equals("math_counter", StringComparison.OrdinalIgnoreCase)
                        && !x.Src.Name.Equals(iterName, StringComparison.OrdinalIgnoreCase)
                        && !x.Src.Name.Equals(cName, StringComparison.OrdinalIgnoreCase)
                        && x.Conn.Output.Equals("OutValue", StringComparison.OrdinalIgnoreCase)
                        && (x.Conn.Input.Equals("SetHitMax", StringComparison.OrdinalIgnoreCase)
                            || x.Conn.Input.Equals("SetValue", StringComparison.OrdinalIgnoreCase)
                            || x.Conn.Input.Equals("SetValueNoFire", StringComparison.OrdinalIgnoreCase)));
                    if (setHitMaxSrc.Src is not null) backupViaSetHitMax = setHitMaxSrc.Src.Name;
                }

                if (backupViaC is not null || backupViaSetHitMax is not null)
                {
                    var bChosen = backupViaC ?? backupViaSetHitMax!;
                    backupName = bChosen;
                    counterName = cName;
                    reverse = cInput.Equals("Add", StringComparison.OrdinalIgnoreCase);
                    usedAsSecondary.Add(bChosen);
                    usedAsSecondary.Add(cName);
                }
                else
                {
                    var hasRefillClosure = eff.DirectRefillToIter
                                           || eff.EnabledHpTriggers.Count > 0
                                           || eff.TriggersPlayerZoneCount
                                           || cOutToIter.DirectRefillToIter
                                           || cOutToIter.EnabledHpTriggers.Count > 0
                                           || cOutToIter.TriggersPlayerZoneCount;

                    if (!sharedAcrossMultipleBosses && hasRefillClosure && cEnt.Max is > 0 and <= 100)
                    {
                        var inferredMass = InferMassPerPlayer(iterName, increase, preferredMassTriggers, incomingByTarget);
                        if (!inferredMass.HasValue && (eff.DirectRefillToIter || cOutToIter.DirectRefillToIter))
                        {
                            inferredMass = InferDirectRefillConstant(iterEnt, increase ? "OnHitMax" : "OnHitMin", byName);
                        }

                        if (inferredMass.HasValue)
                        {
                            counterName = cName;
                            reverse = cInput.Equals("Add", StringComparison.OrdinalIgnoreCase);
                            mass = inferredMass;
                            usedAsSecondary.Add(cName);
                        }
                    }
                }
            }

            // Strictly enforce: when true backup exists, clear mass!
            var effectiveMass = string.IsNullOrWhiteSpace(backupName) && mass.HasValue
                ? mass.Value.ToString(CultureInfo.InvariantCulture)
                : string.Empty;

            var hitbox = SelectMainHitbox(info.HitEdges) ?? string.Empty;
            var hasMultiBar = !string.IsNullOrWhiteSpace(counterName) || !string.IsNullOrWhiteSpace(backupName);

            rawCounters.Add((new BossCounterRow
            {
                Iterator = iterName,
                Backup = backupName ?? string.Empty,
                Counter = counterName ?? string.Empty,
                Mass = effectiveMass,
                Hitbox = hitbox,
                Increase = increase,
                Reverse = reverse,
                Display = iterName,
                HammerId = iterEnt.HammerId,
            }, iterEnt, hasMultiBar));
        }

        rawCounters.RemoveAll(x => usedAsSecondary.Contains(x.Row.Iterator));

        foreach (var (row, ent, hasMultiBar) in rawCounters)
        {
            if (!hasMultiBar && IsLikelyNpcCounter(ent))
            {
                result.Monsters.Add(new BossMonsterRow
                {
                    Identity = ent.HammerId,
                    Display = ent.Name,
                });
            }
            else
            {
                result.Counters.Add(row);
            }
        }

        // Discover Breakables & Breakable-based Monsters
        var seenBreakable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entities.Where(x => x.ClassName is "func_breakable" or "func_physbox" or "func_physbox_multiplayer"))
        {
            if (string.IsNullOrWhiteSpace(e.Name) || hitboxesHittingCounters.Contains(e.Name)) continue;
            if (IsPlayerItemEntity(e)) continue;
            if (!seenBreakable.Add(e.Name)) continue;

            var hasOnBreak = e.Connections.Any(c => c.Output.Equals("OnBreak", StringComparison.OrdinalIgnoreCase));
            incomingByTarget.TryGetValue(e.Name, out var bIn);

            var hasDynamicHealth = bIn is not null && bIn.Any(x =>
                (x.Conn.Input.Equals("AddHealth", StringComparison.OrdinalIgnoreCase)
                 || x.Conn.Input.Equals("SetHealth", StringComparison.OrdinalIgnoreCase))
                && int.TryParse(x.Conn.Param, out var hv) && hv >= 50);

            var validHp = e.Health is >= 500 and < 500000;
            var low = e.Name.ToLowerInvariant();
            var hasSpecialBossKeyword = low.Contains("boss") || low.Contains("cactus") || low.Contains("ultima") || low.Contains("bomp")
                                        || low.Contains("balrog") || low.Contains("nazgul") || low.Contains("yojimbo") || low.Contains("duck");

            if ((hasOnBreak && (validHp || hasDynamicHealth || (hasSpecialBossKeyword && e.Health >= 100)))
                || (hasOnBreak && e.Health >= 9000000 && low.Contains("summon")))
            {
                if ((low.Contains("door") || low.Contains("vent") || low.Contains("wall") || low.Contains("gate") || low.Contains("glass") || low.Contains("barricade") || low.Contains("plank"))
                    && !low.Contains("boss") && !low.Contains("rock") && !low.Contains("npc"))
                {
                    continue;
                }

                if (IsLikelyNpcBreakable(e))
                {
                    if (!string.IsNullOrWhiteSpace(e.HammerId))
                    {
                        result.Monsters.Add(new BossMonsterRow
                        {
                            Identity = e.HammerId,
                            Display = e.Name,
                        });
                    }
                }
                else
                {
                    result.Breakables.Add(new BossBreakableRow
                    {
                        Target = e.Name,
                        Display = e.Name,
                        HammerId = e.HammerId,
                    });
                }
            }
        }

        return result;
    }

    // ==================== CONFIG AUDITOR ====================

    private static List<BossAuditIssue> AuditEntities(BossConfigData cfg, List<Ent> entities)
    {
        var issues = new List<BossAuditIssue>();

        var byName = entities
            .Where(e => !string.IsNullOrWhiteSpace(e.Name))
            .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var byHid = entities
            .Where(e => !string.IsNullOrWhiteSpace(e.HammerId))
            .GroupBy(e => e.HammerId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var incomingByTarget = new Dictionary<string, List<(Ent Src, Conn Conn)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entities)
        {
            foreach (var c in e.Connections)
            {
                if (string.IsNullOrWhiteSpace(c.Target)) continue;
                if (!incomingByTarget.TryGetValue(c.Target, out var list))
                {
                    list = [];
                    incomingByTarget[c.Target] = list;
                }
                list.Add((e, c));
            }
        }

        // 1. Audit Counters
        var seenIter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rc in cfg.Counters)
        {
            var iter = rc.Iterator.Trim();
            if (string.IsNullOrWhiteSpace(iter))
            {
                issues.Add(new("P0", $"Counter ({rc.Display})", "iterator 字段为空", "填写地图中的主 math_counter targetname"));
                continue;
            }

            var subj = $"Counter '{iter}' ({rc.Display})";
            if (!seenIter.Add(iter))
            {
                issues.Add(new("P2", subj, $"重复配置了相同的 iterator '{iter}'", "合并或删除重复项"));
            }

            if (iter.StartsWith("[PR#]", StringComparison.OrdinalIgnoreCase) || TemplateSuffixRegex.IsMatch(iter))
            {
                issues.Add(new("P0", subj, $"iterator 包含非法前缀 [PR#] 或模板后缀", $"改为 '{CleanTargetName(iter)}'"));
            }

            var backup = rc.Backup.Trim();
            var counter = rc.Counter.Trim();
            var hitbox = rc.Hitbox.Trim();
            var hasMass = int.TryParse(rc.Mass.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var massVal);

            if (!string.IsNullOrWhiteSpace(backup) && Eq(backup, iter))
            {
                var sug = FindClosestBackupCounter(byName, iter);
                issues.Add(new("P0", subj, $"backup 错填成了 iterator 自身 ('{backup}')",
                    sug is not null ? $"图内真实 backup 应为 '{sug}'" : "检查图内真实后备计数器"));
            }

            if (!string.IsNullOrWhiteSpace(counter) && Eq(counter, iter))
            {
                issues.Add(new("P0", subj, $"counter 错填成了 iterator 自身 ('{counter}')", "检查图内真实血条格数计数器"));
            }

            if (!string.IsNullOrWhiteSpace(backup) && hasMass)
            {
                issues.Add(new("P1", subj, $"同时填写了 backup='{backup}' 和 mass={massVal}", "规范要求二选一，有真 backup 时应优先保留 backup 并清空 mass"));
            }

            if ((!string.IsNullOrWhiteSpace(backup) || hasMass) && string.IsNullOrWhiteSpace(counter))
            {
                issues.Add(new("P1", subj, $"填写了 {(hasMass ? $"mass={massVal}" : $"backup='{backup}'")} 但缺少 counter 字段", "多血条必须配对填写 counter，单血条请清空 mass/backup"));
            }

            if (!byName.TryGetValue(iter, out var iterEnts))
            {
                issues.Add(new("P0", subj, $"iterator '{iter}' 在当前 VPK 中不存在", "可能地图改版重命名、拼写错误，或由服务器 Stripper 动态注入"));
                continue;
            }

            var iterEnt = iterEnts.FirstOrDefault(e => e.ClassName.Equals("math_counter", StringComparison.OrdinalIgnoreCase));
            if (iterEnt is null)
            {
                issues.Add(new("P0", subj, $"iterator '{iter}' 实际类型为 {iterEnts[0].ClassName} 而非 math_counter", "可能是 Breakable/受击箱误填进了 Counters"));
                continue;
            }

            Ent? barCounterEnt = null;
            if (!string.IsNullOrWhiteSpace(counter))
            {
                if (!byName.TryGetValue(counter, out var cEnts))
                {
                    issues.Add(new("P0", subj, $"counter '{counter}' 在当前 VPK 中不存在", "检查 counter 名称；若为单血条请清空 counter 和 mass"));
                }
                else
                {
                    barCounterEnt = cEnts.FirstOrDefault(e => e.ClassName.Equals("math_counter", StringComparison.OrdinalIgnoreCase));
                    if (barCounterEnt is null)
                    {
                        issues.Add(new("P0", subj, $"counter '{counter}' 实际类型为 {cEnts[0].ClassName} 而非 math_counter", "修正 counter 字段"));
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(backup) && !Eq(backup, iter))
            {
                if (!byName.TryGetValue(backup, out var bEnts))
                {
                    issues.Add(new("P0", subj, $"backup '{backup}' 在当前 VPK 中不存在", "检查 backup 名称"));
                }
                else if (!bEnts.Any(e => e.ClassName.Equals("math_counter", StringComparison.OrdinalIgnoreCase)))
                {
                    issues.Add(new("P0", subj, $"backup '{backup}' 实际类型为 {bEnts[0].ClassName} 而非 math_counter", "修正 backup 字段"));
                }
            }

            // Audit Hitbox
            if (!string.IsNullOrWhiteSpace(hitbox))
            {
                if (hitbox.StartsWith("[PR#]", StringComparison.OrdinalIgnoreCase) || TemplateSuffixRegex.IsMatch(hitbox))
                {
                    issues.Add(new("P0", subj, $"hitbox '{hitbox}' 含原始前缀或模板后缀", $"应改为 '{CleanTargetName(hitbox)}'"));
                }
                else if (hitbox.Contains(','))
                {
                    issues.Add(new("P0", subj, $"hitbox '{hitbox}' 包含逗号分隔多个实体（不支持）", "多受击箱请留空 hitbox 或拆分条目"));
                }
                else if (!byName.TryGetValue(hitbox, out var hbEnts))
                {
                    var realHbs = FindHitboxesForCounter(iter, entities, byName);
                    issues.Add(new("P0", subj, $"hitbox '{hitbox}' 在当前 VPK 中不存在",
                        realHbs.Count > 0 ? $"图内实际受击箱: {string.Join(", ", realHbs)}" : "检查拼写或留空"));
                }
                else
                {
                    var classes = hbEnts.Select(e => e.ClassName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (classes.All(c => c.Equals("math_counter", StringComparison.OrdinalIgnoreCase) || c.StartsWith("logic_", StringComparison.OrdinalIgnoreCase) || c.StartsWith("filter_", StringComparison.OrdinalIgnoreCase)))
                    {
                        var realHbs = FindHitboxesForCounter(iter, entities, byName);
                        issues.Add(new("P0", subj, $"hitbox '{hitbox}' 是逻辑实体 ({classes[0]}) 不可受击",
                            realHbs.Count > 0 ? $"应改为实际受击箱: {string.Join(", ", realHbs)}" : "修改或留空 hitbox"));
                    }
                    else if (classes.All(c => c.StartsWith("prop_", StringComparison.OrdinalIgnoreCase))
                             && !hbEnts.Any(e => e.Connections.Any(c => IsHitOutput(c.Output))))
                    {
                        var realHbs = FindHitboxesForCounter(iter, entities, byName);
                        if (realHbs.Count > 0 && !realHbs.Contains(hitbox, StringComparer.OrdinalIgnoreCase))
                        {
                            issues.Add(new("P2", subj, $"hitbox '{hitbox}' 为无受击 I/O 的 {classes[0]} 视觉模型",
                                $"真正触发扣血的受击箱为: {string.Join(", ", realHbs)}"));
                        }
                    }
                }
            }

            // Audit reverse direction
            if (barCounterEnt is not null)
            {
                var (cAdd, cSub, cHitMax, cHitMin, ev) = MeasureBarCounterDirection(iterEnt, rc.Increase, barCounterEnt, byName);
                if ((cAdd > 0) != (cSub > 0))
                {
                    var actualReverse = cAdd > 0;
                    var confirmed = actualReverse ? (cHitMax || barCounterEnt.Start < barCounterEnt.Max) : (cHitMin || barCounterEnt.Start > barCounterEnt.Min);
                    if (actualReverse != rc.Reverse && confirmed)
                    {
                        issues.Add(new("P1", subj,
                            $"reverse 方向不符: 当前为 {rc.Reverse.ToString().ToLowerInvariant()}，实测 counter '{barCounterEnt.Name}' (min={barCounterEnt.Min}, max={barCounterEnt.Max}, start={barCounterEnt.Start}) 由 {ev} 驱动",
                            $"应改为 reverse={actualReverse.ToString().ToLowerInvariant()}"));
                    }
                }
            }

            // Audit mass vs true backup or actual triggers
            if (hasMass && barCounterEnt is not null && string.IsNullOrWhiteSpace(backup))
            {
                var realBackup = FindRealBackupFor(iterEnt, rc.Increase, barCounterEnt, byName, incomingByTarget);
                if (realBackup is not null)
                {
                    issues.Add(new("P2", subj, $"当前使用 mass={massVal}，但图内存在完整真 backup 计数器 '{realBackup}'",
                        $"建议优先改为 backup=\"{realBackup}\" 并清空 mass"));
                }
                else
                {
                    var allMass = CollectAllPossibleMassValues(iter, incomingByTarget);
                    if (allMass.Count > 0 && !allMass.Contains(massVal))
                    {
                        issues.Add(new("P1", subj, $"mass={massVal} 在图内所有加血触发器中均未出现",
                            $"图内实际加血触发器数值为: [{string.Join(", ", allMass.OrderBy(x => x))}]"));
                    }
                }
            }
        }

        // 2. Audit Breakables
        foreach (var rb in cfg.Breakables)
        {
            var tgt = rb.Target.Trim();
            if (string.IsNullOrWhiteSpace(tgt))
            {
                issues.Add(new("P0", $"Breakable ({rb.Display})", "target 字段为空", "填写可破坏实体 targetname"));
                continue;
            }

            var subj = $"Breakable '{tgt}' ({rb.Display})";
            if (tgt.StartsWith("[PR#]", StringComparison.OrdinalIgnoreCase) || TemplateSuffixRegex.IsMatch(tgt))
            {
                issues.Add(new("P0", subj, $"target '{tgt}' 包含 [PR#] 前缀或模板后缀", $"应改为 '{CleanTargetName(tgt)}'"));
                continue;
            }

            if (!byName.TryGetValue(tgt, out var bEnts))
            {
                issues.Add(new("P0", subj, $"target '{tgt}' 在当前 VPK 中不存在", "可能拼写错误或地图改版"));
                continue;
            }

            if (bEnts.All(e => e.ClassName.Equals("math_counter", StringComparison.OrdinalIgnoreCase)))
            {
                issues.Add(new("P0", subj, $"target '{tgt}' 实际类型为 math_counter（填错板块）", "应移至 Counters 板块并将 target 改为 iterator"));
            }
            else if (bEnts.All(e => e.Health >= 999999)
                     && bEnts.Any(e => e.Connections.Any(c => IsHitOutput(c.Output) && byName.TryGetValue(c.Target, out var tl) && tl.Any(t => t.ClassName.Equals("math_counter", StringComparison.OrdinalIgnoreCase)))))
            {
                var cntName = bEnts.SelectMany(e => e.Connections)
                    .FirstOrDefault(c => IsHitOutput(c.Output) && byName.TryGetValue(c.Target, out var tl) && tl.Any(t => t.ClassName.Equals("math_counter", StringComparison.OrdinalIgnoreCase)))?.Target;
                issues.Add(new("P1", subj, $"该 Breakable 血量为 {bEnts[0].Health}（无敌受击箱），实际驱动 math_counter '{cntName}'",
                    $"应移至 Counters，iterator='{cntName}'、hitbox='{tgt}'"));
            }
        }

        // 3. Audit Monsters
        foreach (var rm in cfg.Monsters)
        {
            var id = rm.Identity.Trim();
            if (string.IsNullOrWhiteSpace(id)) continue;
            var subj = $"Monster '{id}' ({rm.Display})";
            if (!byHid.TryGetValue(id, out var mEnts))
            {
                issues.Add(new("P0", subj, $"HammerUniqueId '{id}' 在当前 VPK 中不存在", "地图重编译后 HammerID 可能已变化，需重新获取"));
            }
            else if (!mEnts.Any(e => e.ClassName is "math_counter" or "func_breakable" or "func_physbox" or "func_physbox_multiplayer" || e.ClassName.StartsWith("prop_", StringComparison.OrdinalIgnoreCase)))
            {
                issues.Add(new("P0", subj, $"HammerID '{id}' 当前指向非 Boss 实体 '{mEnts[0].Name}' ({mEnts[0].ClassName})", "HammerID 已串位，需重新获取"));
            }
        }

        return issues;
    }

    // ==================== GRAPH HELPERS ====================

    private static bool IsDamageableClass(string cls)
        => cls is "func_physbox" or "func_physbox_multiplayer" or "func_breakable" or "prop_dynamic" or "prop_dynamic_override" or "func_button";

    private static bool IsHitOutput(string output)
        => output.Equals("OnHealthChanged", StringComparison.OrdinalIgnoreCase)
           || output.Equals("OnDamaged", StringComparison.OrdinalIgnoreCase)
           || output.Equals("OnTakeDamage", StringComparison.OrdinalIgnoreCase);

    private static EmptyEffects TraceEmptyChain(
        Ent iterEnt,
        string emptyOut,
        Dictionary<string, List<Ent>> byName,
        Dictionary<string, List<Ent>> countersByName)
    {
        var eff = new EmptyEffects();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Walk(Ent src, string requiredOutput, int depth)
        {
            if (depth > 3) return;
            foreach (var c in src.Connections.Where(x => x.Output.Equals(requiredOutput, StringComparison.OrdinalIgnoreCase)))
            {
                var tgt = c.Target.Equals("!self", StringComparison.OrdinalIgnoreCase) ? src.Name : c.Target;
                if (string.IsNullOrWhiteSpace(tgt)) continue;

                if (tgt.Equals(iterEnt.Name, StringComparison.OrdinalIgnoreCase)
                    && c.Input is "SetValue" or "SetValueNoFire" or "Add" or "Subtract")
                {
                    eff.DirectRefillToIter = true;
                    if (double.TryParse(c.Param, NumberStyles.Any, CultureInfo.InvariantCulture, out var rp) && rp >= 9999)
                    {
                        eff.SelfClampMaxRefill = true;
                    }
                }

                if (c.Input is "Enable" or "Toggle" or "Trigger" or "StartTouch" or "CountPlayersInZone"
                    && byName.TryGetValue(tgt, out var tlist))
                {
                    foreach (var te in tlist)
                    {
                        if (te.ClassName.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase)
                            && te.Connections.Any(tc => tc.Target.Equals(iterEnt.Name, StringComparison.OrdinalIgnoreCase)
                                                        && tc.Input is "Add" or "Subtract" or "SetValue"))
                        {
                            eff.EnabledHpTriggers.Add(te.Name);
                        }
                        else if (te.ClassName.Equals("game_zone_player", StringComparison.OrdinalIgnoreCase))
                        {
                            eff.TriggersPlayerZoneCount = true;
                        }
                    }
                }

                if (c.Input.Equals("GetValue", StringComparison.OrdinalIgnoreCase)
                    && countersByName.ContainsKey(tgt)
                    && !tgt.Equals(iterEnt.Name, StringComparison.OrdinalIgnoreCase))
                {
                    eff.GetValueCounters.Add(tgt);
                }

                if ((c.Input.Equals("Add", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Subtract", StringComparison.OrdinalIgnoreCase))
                    && countersByName.ContainsKey(tgt)
                    && !tgt.Equals(iterEnt.Name, StringComparison.OrdinalIgnoreCase))
                {
                    eff.DirectCounterOps.Add((tgt, c.Input));
                }

                if (!byName.TryGetValue(tgt, out var nextEnts)) continue;
                foreach (var ne in nextEnts)
                {
                    if (!visited.Add($"{ne.ClassName}:{ne.Name}:{c.Input}")) continue;

                    if (c.Input.StartsWith("FireUser", StringComparison.OrdinalIgnoreCase) && c.Input.Length == 9)
                        Walk(ne, "OnUser" + c.Input[8], depth + 1);
                    else if (ne.ClassName.Equals("logic_relay", StringComparison.OrdinalIgnoreCase) && c.Input.Equals("Trigger", StringComparison.OrdinalIgnoreCase))
                        Walk(ne, "OnTrigger", depth + 1);
                    else if (ne.ClassName.StartsWith("filter_", StringComparison.OrdinalIgnoreCase) && c.Input.Equals("TestActivator", StringComparison.OrdinalIgnoreCase))
                        Walk(ne, "OnPass", depth + 1);
                    else if (ne.ClassName.Equals("game_zone_player", StringComparison.OrdinalIgnoreCase) && c.Input.Equals("CountPlayersInZone", StringComparison.OrdinalIgnoreCase))
                        Walk(ne, "OnPlayerInZone", depth + 1);
                    else if (ne.ClassName.Equals("logic_branch", StringComparison.OrdinalIgnoreCase) && (c.Input.Equals("Test", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("ToggleTest", StringComparison.OrdinalIgnoreCase)))
                    {
                        Walk(ne, "OnFalse", depth + 1);
                        Walk(ne, "OnTrue", depth + 1);
                    }
                    else if (ne.ClassName.Equals("logic_case", StringComparison.OrdinalIgnoreCase) && (c.Input.Equals("InValue", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("PickRandom", StringComparison.OrdinalIgnoreCase)))
                    {
                        foreach (var oc in ne.Connections.Select(x => x.Output).Where(o => o.StartsWith("OnCase", StringComparison.OrdinalIgnoreCase) || o.Equals("OnDefault", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase))
                            Walk(ne, oc, depth + 1);
                    }
                }
            }
        }

        Walk(iterEnt, emptyOut, 0);
        return eff;
    }

    private static OnGetValueEffects TraceOnGetValue(
        Ent bEnt,
        string iterName,
        Dictionary<string, List<Ent>> byName,
        Dictionary<string, List<Ent>> countersByName)
    {
        var res = new OnGetValueEffects();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Walk(Ent src, string reqOut, int depth)
        {
            if (depth > 2) return;
            foreach (var c in src.Connections.Where(x => x.Output.Equals(reqOut, StringComparison.OrdinalIgnoreCase)))
            {
                var tgt = c.Target.Equals("!self", StringComparison.OrdinalIgnoreCase) ? src.Name : c.Target;
                if (string.IsNullOrWhiteSpace(tgt)) continue;

                if (tgt.Equals(iterName, StringComparison.OrdinalIgnoreCase)
                    && c.Input is "SetValue" or "SetValueNoFire" or "Add" or "Subtract")
                {
                    res.WritesBackToIter = true;
                }

                if (tgt.Equals(bEnt.Name, StringComparison.OrdinalIgnoreCase)
                    && (c.Input.Equals("Add", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Subtract", StringComparison.OrdinalIgnoreCase)))
                {
                    res.SelfCounterOps.Add(c.Input);
                }
                else if (countersByName.ContainsKey(tgt)
                         && !tgt.Equals(iterName, StringComparison.OrdinalIgnoreCase)
                         && !tgt.Equals(bEnt.Name, StringComparison.OrdinalIgnoreCase)
                         && (c.Input.Equals("Add", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Subtract", StringComparison.OrdinalIgnoreCase)))
                {
                    res.OtherCounterOps.Add((tgt, c.Input));
                }

                if (c.Input is "Enable" or "Toggle" or "Trigger" && byName.TryGetValue(tgt, out var tlist))
                {
                    foreach (var te in tlist)
                    {
                        if (te.ClassName.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase)
                            && te.Connections.Any(tc => tc.Target.Equals(iterName, StringComparison.OrdinalIgnoreCase)
                                                        && tc.Input is "Add" or "Subtract"))
                        {
                            res.EnabledHpTriggers.Add(te.Name);
                        }
                    }
                }

                if (byName.TryGetValue(tgt, out var nextEnts))
                {
                    foreach (var ne in nextEnts)
                    {
                        if (!visited.Add($"{ne.ClassName}:{ne.Name}:{c.Input}")) continue;
                        if (ne.ClassName.Equals("logic_relay", StringComparison.OrdinalIgnoreCase) && c.Input.Equals("Trigger", StringComparison.OrdinalIgnoreCase))
                            Walk(ne, "OnTrigger", depth + 1);
                        else if (c.Input.StartsWith("FireUser", StringComparison.OrdinalIgnoreCase) && c.Input.Length == 9)
                            Walk(ne, "OnUser" + c.Input[8], depth + 1);
                    }
                }
            }
        }

        Walk(bEnt, "OnGetValue", 0);
        return res;
    }

    private static bool IsTrueBackupCounter(Ent bEnt, OnGetValueEffects gvEff, Dictionary<string, List<(Ent Src, Conn Conn)>> incomingByTarget)
    {
        if (gvEff.WritesBackToIter) return true;
        if (incomingByTarget.TryGetValue(bEnt.Name, out var bIn))
        {
            return bIn.Any(x =>
                (x.Conn.Input.Equals("Add", StringComparison.OrdinalIgnoreCase)
                 || x.Conn.Input.Equals("SetValue", StringComparison.OrdinalIgnoreCase)
                 || x.Conn.Input.Equals("SetValueNoFire", StringComparison.OrdinalIgnoreCase))
                && !x.Src.Name.Equals(bEnt.Name, StringComparison.OrdinalIgnoreCase));
        }
        return false;
    }

    private static EmptyEffects TraceChainForTarget(
        Ent startEnt,
        string targetIterName,
        Dictionary<string, List<Ent>> byName,
        Dictionary<string, List<Ent>> countersByName)
    {
        var eff = new EmptyEffects();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Walk(Ent src, string reqOut, int depth)
        {
            if (depth > 3) return;
            foreach (var c in src.Connections.Where(x => x.Output.Equals(reqOut, StringComparison.OrdinalIgnoreCase)))
            {
                var tgt = c.Target.Equals("!self", StringComparison.OrdinalIgnoreCase) ? src.Name : c.Target;
                if (string.IsNullOrWhiteSpace(tgt)) continue;

                if (tgt.Equals(targetIterName, StringComparison.OrdinalIgnoreCase)
                    && c.Input is "SetValue" or "SetValueNoFire" or "Add" or "Subtract")
                {
                    eff.DirectRefillToIter = true;
                }

                if (c.Input.Equals("GetValue", StringComparison.OrdinalIgnoreCase) && countersByName.ContainsKey(tgt))
                {
                    eff.GetValueCounters.Add(tgt);
                }

                if (c.Input is "Enable" or "Toggle" or "Trigger" or "StartTouch" or "CountPlayersInZone"
                    && byName.TryGetValue(tgt, out var tlist))
                {
                    foreach (var te in tlist)
                    {
                        if (te.ClassName.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase)
                            && te.Connections.Any(tc => tc.Target.Equals(targetIterName, StringComparison.OrdinalIgnoreCase)
                                                        && tc.Input is "Add" or "Subtract" or "SetValue"))
                        {
                            eff.EnabledHpTriggers.Add(te.Name);
                        }
                        else if (te.ClassName.Equals("game_zone_player", StringComparison.OrdinalIgnoreCase))
                        {
                            eff.TriggersPlayerZoneCount = true;
                        }
                    }
                }

                if (!byName.TryGetValue(tgt, out var nextEnts)) continue;
                foreach (var ne in nextEnts)
                {
                    if (!visited.Add($"{ne.ClassName}:{ne.Name}:{c.Input}")) continue;
                    if (ne.ClassName.Equals("logic_relay", StringComparison.OrdinalIgnoreCase) && c.Input.Equals("Trigger", StringComparison.OrdinalIgnoreCase))
                        Walk(ne, "OnTrigger", depth + 1);
                    else if (ne.ClassName.StartsWith("filter_", StringComparison.OrdinalIgnoreCase) && c.Input.Equals("TestActivator", StringComparison.OrdinalIgnoreCase))
                        Walk(ne, "OnPass", depth + 1);
                    else if (ne.ClassName.Equals("game_zone_player", StringComparison.OrdinalIgnoreCase) && c.Input.Equals("CountPlayersInZone", StringComparison.OrdinalIgnoreCase))
                        Walk(ne, "OnPlayerInZone", depth + 1);
                    else if (ne.ClassName.Equals("logic_branch", StringComparison.OrdinalIgnoreCase) && (c.Input.Equals("Test", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("ToggleTest", StringComparison.OrdinalIgnoreCase)))
                    {
                        Walk(ne, "OnFalse", depth + 1);
                        Walk(ne, "OnTrue", depth + 1);
                    }
                    else if (ne.ClassName.Equals("logic_case", StringComparison.OrdinalIgnoreCase) && (c.Input.Equals("InValue", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("PickRandom", StringComparison.OrdinalIgnoreCase)))
                    {
                        foreach (var oc in ne.Connections.Select(x => x.Output).Where(o => o.StartsWith("OnCase", StringComparison.OrdinalIgnoreCase) || o.Equals("OnDefault", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase))
                            Walk(ne, oc, depth + 1);
                    }
                    else if (c.Input.StartsWith("FireUser", StringComparison.OrdinalIgnoreCase) && c.Input.Length == 9)
                        Walk(ne, "OnUser" + c.Input[8], depth + 1);
                }
            }
        }

        foreach (var startOut in new[] { "OutValue", "OnChangedFromMin", "OnChangedFromMax", "OnGetValue" })
            Walk(startEnt, startOut, 0);

        return eff;
    }

    private static int? InferMassPerPlayer(
        string iterName,
        bool increase,
        HashSet<string> preferredTriggers,
        Dictionary<string, List<(Ent Src, Conn Conn)>> incomingByTarget)
    {
        if (!incomingByTarget.TryGetValue(iterName, out var inc)) return null;
        var addInput = increase ? "Subtract" : "Add";

        var candidates = inc
            .Where(x => (x.Src.ClassName.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase)
                         || x.Src.ClassName.StartsWith("filter_", StringComparison.OrdinalIgnoreCase)
                         || x.Src.ClassName.Equals("game_zone_player", StringComparison.OrdinalIgnoreCase)
                         || x.Src.ClassName.Equals("logic_relay", StringComparison.OrdinalIgnoreCase))
                        && (x.Conn.Input.Equals(addInput, StringComparison.OrdinalIgnoreCase) || x.Conn.Input.Equals("Add", StringComparison.OrdinalIgnoreCase))
                        && double.TryParse(x.Conn.Param, NumberStyles.Any, CultureInfo.InvariantCulture, out var dv)
                        && dv is >= 5 and <= 3000)
            .Select(x =>
            {
                var val = (int)Math.Round(double.Parse(x.Conn.Param, CultureInfo.InvariantCulture));
                var low = x.Src.Name.ToLowerInvariant();
                var score = 0;
                if (preferredTriggers.Contains(x.Src.Name)) score += 100;
                if (x.Src.ClassName.Equals("trigger_multiple", StringComparison.OrdinalIgnoreCase)) score += 25;
                else if (x.Src.ClassName.StartsWith("filter_", StringComparison.OrdinalIgnoreCase) || x.Src.ClassName.Equals("game_zone_player", StringComparison.OrdinalIgnoreCase)) score += 20;
                else if (x.Src.ClassName.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase)) score += 15;
                if (x.Conn.Output.Equals("OnStartTouch", StringComparison.OrdinalIgnoreCase) || x.Conn.Output.Equals("OnPass", StringComparison.OrdinalIgnoreCase) || x.Conn.Output.Equals("OnPlayerInZone", StringComparison.OrdinalIgnoreCase)) score += 15;
                if (low.Contains("multi") || low.Contains("hp") || low.Contains("add") || low.Contains("scale") || low.Contains("boss")) score += 10;
                if (low.Contains("heal") || low.Contains("regen") || low.Contains("hurt") || low.Contains("zm") || low.Contains("zombie")) score -= 50;
                return (Val: val, Score: score);
            })
            .OrderByDescending(x => x.Score)
            .ToList();

        return candidates.Count > 0 ? candidates[0].Val : null;
    }

    private static int? InferDirectRefillConstant(Ent iterEnt, string emptyOut, Dictionary<string, List<Ent>> byName)
    {
        foreach (var c in iterEnt.Connections.Where(x => x.Output.Equals(emptyOut, StringComparison.OrdinalIgnoreCase)))
        {
            var tgt = c.Target.Equals("!self", StringComparison.OrdinalIgnoreCase) ? iterEnt.Name : c.Target;
            if (tgt.Equals(iterEnt.Name, StringComparison.OrdinalIgnoreCase)
                && c.Input is "SetValue" or "SetValueNoFire" or "Add"
                && double.TryParse(c.Param, NumberStyles.Any, CultureInfo.InvariantCulture, out var dv)
                && dv is >= 10 and <= 50000)
            {
                return (int)Math.Round(dv);
            }

            if (c.Input.Equals("Trigger", StringComparison.OrdinalIgnoreCase) && byName.TryGetValue(tgt, out var rl))
            {
                foreach (var r in rl.Where(x => x.ClassName.Equals("logic_relay", StringComparison.OrdinalIgnoreCase)))
                {
                    var rc = r.Connections.FirstOrDefault(x => x.Target.Equals(iterEnt.Name, StringComparison.OrdinalIgnoreCase)
                        && x.Input is "SetValue" or "SetValueNoFire" or "Add"
                        && double.TryParse(x.Param, NumberStyles.Any, CultureInfo.InvariantCulture, out var rdv) && rdv is >= 10 and <= 50000);
                    if (rc is not null) return (int)Math.Round(double.Parse(rc.Param, CultureInfo.InvariantCulture));
                }
            }
        }
        return null;
    }

    private static string? SelectMainHitbox(List<HitEdge> edges)
    {
        var withModel = edges.Where(e => e.HitboxName.Length > 1 && e.HasModel).ToList();
        if (withModel.Count == 0) return null;

        var distinctNames = withModel.Select(e => e.HitboxName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinctNames.Count == 1) return distinctNames[0];

        var filtered = withModel.Where(e =>
        {
            var low = e.HitboxName.ToLowerInvariant();
            return !low.Contains("nade") && !low.Contains("grenade") && !low.Contains("knife") && !low.Contains("item");
        }).ToList();

        var filteredNames = filtered.Select(e => e.HitboxName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (filteredNames.Count == 1) return filteredNames[0];

        var gunshot = filtered.Where(e => e.Damage <= 1.01 && e.Output.Equals("OnHealthChanged", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.HitboxName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return gunshot.Count == 1 ? gunshot[0] : null;
    }

    private static bool IsLikelyNpcCounter(Ent ent)
    {
        if (string.IsNullOrWhiteSpace(ent.HammerId) || !ent.IsFromSubLump) return false;
        var low = ent.Name.ToLowerInvariant();
        if (low.Contains("boss") || low.Contains("laser") || low.Contains("ending") || low.Contains("final")
            || low.Contains("bahamut") || low.Contains("sephiroth") || low.Contains("genesis")
            || low.Contains("lilith") || low.Contains("garland") || low.Contains("tyrant")
            || low.Contains("shadowlord") || low.Contains("shiva") || low.Contains("jenova")
            || low.Contains("ifrit") || low.Contains("cactus"))
            return false;

        return low.Contains("npc") || low.Contains("golem") || low.Contains("parasitic")
               || low.Contains("barnacle") || low.Contains("headcrab") || low.Contains("guard")
               || low.Contains("summon") || low.Contains("drone") || low.Contains("creeper")
               || low.Contains("crystal");
    }

    private static bool IsLikelyNpcBreakable(Ent ent)
    {
        if (string.IsNullOrWhiteSpace(ent.HammerId)) return false;
        var low = ent.Name.ToLowerInvariant();
        if (low.Contains("boss") && !low.Contains("duck") && !low.Contains("cactus")) return false;
        if (low.Contains("radio") || low.Contains("yojimbo") || low.Contains("ultima") || low.Contains("shield") || low.Contains("bomp")) return false;

        return low.Contains("npc") || low.Contains("barnacle") || low.Contains("headcrab")
               || low.Contains("summon") || low.Contains("duck") || low.Contains("balrog")
               || low.Contains("nazgul") || low.Contains("gaol") || low.Contains("rock_body")
               || low.Contains("barrier_template") || low.Contains("crystall") || low.Contains("woodblock")
               || EnemyCoreRegex.IsMatch(low);
    }

    private static List<string> FindHitboxesForCounter(string iterName, List<Ent> entities, Dictionary<string, List<Ent>> byName)
    {
        var hits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entities.Where(x => IsDamageableClass(x.ClassName)))
        {
            foreach (var c in e.Connections.Where(c => IsHitOutput(c.Output)))
            {
                if (ReachesCounter(e, c, iterName, byName, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase))
                    && !string.IsNullOrWhiteSpace(e.Name))
                {
                    hits.Add(e.Name);
                }
            }
        }
        return hits.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool ReachesCounter(Ent cur, Conn c, string targetCounter, Dictionary<string, List<Ent>> byName, int depth, HashSet<string> vis)
    {
        if (depth > 3) return false;
        var tgt = c.Target.Equals("!self", StringComparison.OrdinalIgnoreCase) ? cur.Name : c.Target;
        if (tgt.Equals(targetCounter, StringComparison.OrdinalIgnoreCase)
            && (c.Input.Equals("Subtract", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("Add", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (!byName.TryGetValue(tgt, out var next)) return false;
        foreach (var ne in next)
        {
            if (!vis.Add($"{ne.ClassName}:{ne.Name}:{c.Input}")) continue;
            if (ne.ClassName.StartsWith("filter_", StringComparison.OrdinalIgnoreCase) && c.Input.Equals("TestActivator", StringComparison.OrdinalIgnoreCase)
                && ne.Connections.Where(x => x.Output.Equals("OnPass", StringComparison.OrdinalIgnoreCase)).Any(nc => ReachesCounter(ne, nc, targetCounter, byName, depth + 1, vis)))
                return true;
            if (ne.ClassName.Equals("logic_relay", StringComparison.OrdinalIgnoreCase) && c.Input.Equals("Trigger", StringComparison.OrdinalIgnoreCase)
                && ne.Connections.Where(x => x.Output.Equals("OnTrigger", StringComparison.OrdinalIgnoreCase)).Any(nc => ReachesCounter(ne, nc, targetCounter, byName, depth + 1, vis)))
                return true;
            if (ne.ClassName.Equals("logic_branch", StringComparison.OrdinalIgnoreCase) && (c.Input.Equals("Test", StringComparison.OrdinalIgnoreCase) || c.Input.Equals("ToggleTest", StringComparison.OrdinalIgnoreCase))
                && ne.Connections.Where(x => x.Output is "OnFalse" or "OnTrue").Any(nc => ReachesCounter(ne, nc, targetCounter, byName, depth + 1, vis)))
                return true;
            if (c.Input.StartsWith("FireUser", StringComparison.OrdinalIgnoreCase) && c.Input.Length == 9
                && ne.Connections.Where(x => x.Output.Equals("OnUser" + c.Input[8], StringComparison.OrdinalIgnoreCase)).Any(nc => ReachesCounter(ne, nc, targetCounter, byName, depth + 1, vis)))
                return true;
        }
        return false;
    }

    private static (int AddOps, int SubOps, bool HasHitMax, bool HasHitMin, string Evidence) MeasureBarCounterDirection(
        Ent iterEnt, bool increase, Ent barCounter, Dictionary<string, List<Ent>> byName)
    {
        var emptyOut = increase ? "OnHitMax" : "OnHitMin";
        int addOps = 0, subOps = 0;
        var ev = new List<string>();
        var vis = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Walk(Ent src, string reqOut, int depth)
        {
            if (depth > 3) return;
            foreach (var c in src.Connections.Where(x => x.Output.Equals(reqOut, StringComparison.OrdinalIgnoreCase)))
            {
                var tgt = c.Target.Equals("!self", StringComparison.OrdinalIgnoreCase) ? src.Name : c.Target;
                if (tgt.Equals(barCounter.Name, StringComparison.OrdinalIgnoreCase))
                {
                    if (c.Input.Equals("Add", StringComparison.OrdinalIgnoreCase)) { addOps++; ev.Add($"{src.Name}.{reqOut}->{tgt}.Add({c.Param})"); }
                    else if (c.Input.Equals("Subtract", StringComparison.OrdinalIgnoreCase)) { subOps++; ev.Add($"{src.Name}.{reqOut}->{tgt}.Subtract({c.Param})"); }
                    else if (c.Input.Equals("GetValue", StringComparison.OrdinalIgnoreCase) && vis.Add($"GV:{barCounter.Name}"))
                        Walk(barCounter, "OnGetValue", depth + 1);
                }
                else if (byName.TryGetValue(tgt, out var nlist))
                {
                    foreach (var ne in nlist)
                    {
                        if (!vis.Add($"{ne.ClassName}:{ne.Name}:{c.Input}")) continue;
                        if (ne.ClassName.Equals("math_counter", StringComparison.OrdinalIgnoreCase) && c.Input.Equals("GetValue", StringComparison.OrdinalIgnoreCase))
                            Walk(ne, "OnGetValue", depth + 1);
                        else if (ne.ClassName.Equals("logic_relay", StringComparison.OrdinalIgnoreCase) && c.Input.Equals("Trigger", StringComparison.OrdinalIgnoreCase))
                            Walk(ne, "OnTrigger", depth + 1);
                        else if (c.Input.StartsWith("FireUser", StringComparison.OrdinalIgnoreCase) && c.Input.Length == 9)
                            Walk(ne, "OnUser" + c.Input[8], depth + 1);
                    }
                }
            }
        }

        Walk(iterEnt, emptyOut, 0);
        var hasHitMax = barCounter.Connections.Any(c => c.Output.Equals("OnHitMax", StringComparison.OrdinalIgnoreCase));
        var hasHitMin = barCounter.Connections.Any(c => c.Output.Equals("OnHitMin", StringComparison.OrdinalIgnoreCase));
        return (addOps, subOps, hasHitMax, hasHitMin, string.Join(", ", ev.Distinct().Take(2)));
    }

    private static string? FindRealBackupFor(
        Ent iterEnt, bool increase, Ent barCounter,
        Dictionary<string, List<Ent>> byName,
        Dictionary<string, List<(Ent Src, Conn Conn)>> incomingByTarget)
    {
        var emptyOut = increase ? "OnHitMax" : "OnHitMin";
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in iterEnt.Connections.Where(x => x.Output.Equals(emptyOut, StringComparison.OrdinalIgnoreCase) && x.Input.Equals("GetValue", StringComparison.OrdinalIgnoreCase)))
            if (!Eq(c.Target, iterEnt.Name) && !Eq(c.Target, barCounter.Name)) candidates.Add(c.Target);
        foreach (var c in barCounter.Connections.Where(x => x.Output.Equals("OutValue", StringComparison.OrdinalIgnoreCase) && x.Input.Equals("GetValue", StringComparison.OrdinalIgnoreCase)))
            if (!Eq(c.Target, iterEnt.Name) && !Eq(c.Target, barCounter.Name)) candidates.Add(c.Target);

        // Also check SetHitMax / SetValue incoming from another math_counter (like ze_temple_raider_p, ze_toaster_p)
        if (incomingByTarget.TryGetValue(iterEnt.Name, out var incToIter))
        {
            foreach (var x in incToIter.Where(x => x.Src.ClassName.Equals("math_counter", StringComparison.OrdinalIgnoreCase)
                                                   && !Eq(x.Src.Name, iterEnt.Name) && !Eq(x.Src.Name, barCounter.Name)
                                                   && x.Conn.Output.Equals("OutValue", StringComparison.OrdinalIgnoreCase)
                                                   && x.Conn.Input is "SetHitMax" or "SetValue" or "SetValueNoFire"))
            {
                candidates.Add(x.Src.Name);
            }
        }

        foreach (var cand in candidates)
        {
            if (!byName.TryGetValue(cand, out var bl)) continue;
            var bEnt = bl.FirstOrDefault(e => e.ClassName.Equals("math_counter", StringComparison.OrdinalIgnoreCase));
            if (bEnt is null) continue;
            var writesBack = bEnt.Connections.Any(c =>
                (c.Output.Equals("OnGetValue", StringComparison.OrdinalIgnoreCase) || c.Output.Equals("OutValue", StringComparison.OrdinalIgnoreCase))
                && Eq(c.Target, iterEnt.Name)
                && c.Input is "SetValue" or "SetValueNoFire" or "SetHitMax" or "Add" or "Subtract");
            var receivesDynamic = incomingByTarget.TryGetValue(bEnt.Name, out var bIn) && bIn.Any(x =>
                x.Conn.Input is "Add" or "SetValue" or "SetValueNoFire" && !Eq(x.Src.Name, bEnt.Name));
            if (writesBack && receivesDynamic) return bEnt.Name;
        }
        return null;
    }

    private static HashSet<int> CollectAllPossibleMassValues(string iterName, Dictionary<string, List<(Ent Src, Conn Conn)>> incomingByTarget)
    {
        var vals = new HashSet<int>();
        if (!incomingByTarget.TryGetValue(iterName, out var inc)) return vals;
        foreach (var (_, c) in inc)
        {
            if (c.Input is "Add" or "Subtract" or "SetValue" or "SetValueNoFire"
                && double.TryParse(c.Param, NumberStyles.Any, CultureInfo.InvariantCulture, out var dv)
                && dv is >= 2 and <= 50000)
            {
                vals.Add((int)Math.Round(dv));
            }
        }
        return vals;
    }

    private static string? FindClosestBackupCounter(Dictionary<string, List<Ent>> byName, string iterName)
        => byName.Values.SelectMany(x => x)
            .Where(e => e.ClassName.Equals("math_counter", StringComparison.OrdinalIgnoreCase)
                        && !Eq(e.Name, iterName)
                        && e.Name.Contains(iterName, StringComparison.OrdinalIgnoreCase)
                        && e.Name.Contains("backup", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Name)
            .FirstOrDefault();

    private static bool Eq(string? a, string? b)
        => string.Equals(a?.Trim() ?? string.Empty, b?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    private static string CleanTargetName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim();
        if (s.StartsWith("[PR#]", StringComparison.OrdinalIgnoreCase)) s = s[5..];
        var amp = s.IndexOf('&');
        if (amp > 0 && TemplateSuffixRegex.IsMatch(s[amp..])) s = s[..amp];
        return s;
    }

    private static string CleanParam(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim();
        if (s.StartsWith("[PR#]", StringComparison.OrdinalIgnoreCase)) s = s[5..];
        return s;
    }
}
