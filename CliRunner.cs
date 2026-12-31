using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using VpkToConfigs.Core;

namespace VpkToConfigs;

internal static class CliRunner
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Any(a => a is "--help" or "-h" or "/?"))
        {
            Usage();
            return 0;
        }

        var options = Options.Parse(args);

        if (options is null)
        {
            Usage();
            return 1;
        }

        NetworkHelper.ApplyProxy(AppSettings.Load().Proxy);

        if (options.AuditEntWatchPath is not null)
        {
            return RunAuditEntWatch(options);
        }

        Console.WriteLine($"VpkToConfigs - {options.Provider} -> {options.TargetLanguage}");

        var (resolved, warning, isVpk) = MapExtractor.ResolveInputPath(options.Input);

        if (warning is not null)
        {
            Console.WriteLine(warning);
        }

        if (resolved is null)
        {
            Console.Error.WriteLine($"无效输入: {options.Input}");
            return 1;
        }

        var resolvedOptions = new Options
        {
            Input = resolved,
            Output = options.Output,
            Provider = options.Provider,
            Key = options.Key,
            Endpoint = options.Endpoint,
            Model = options.Model,
            TargetLanguage = options.TargetLanguage,
            Email = options.Email,
            AppId = options.AppId,
            Secret = options.Secret,
            SecretId = options.SecretId,
            SecretKey = options.SecretKey,
            Region = options.Region,
            Repo = options.Repo,
            MapName = options.MapName,
            Author = options.Author,
            Force = options.Force,
            DelayMs = options.DelayMs,
            DryRun = options.DryRun,
            NoBackup = options.NoBackup,
            Quiet = options.Quiet,
            BossesOnly = options.BossesOnly,
            EntWatchOnly = options.EntWatchOnly,
            IncludePrimaryWeapons = options.IncludePrimaryWeapons,
            UnpackEntitiesOnly = options.UnpackEntitiesOnly,
            AuditEntWatchPath = options.AuditEntWatchPath,
        };

        if (resolvedOptions.UnpackEntitiesOnly)
        {
            if (!isVpk)
            {
                Console.Error.WriteLine("--unpack 仅支持 VPK 或地图文件夹输入。");
                return 1;
            }

            return await RunUnpackEntitiesAsync(resolvedOptions);
        }

        if (resolvedOptions.BossesOnly)
        {
            if (!isVpk)
            {
                Console.Error.WriteLine("--bosses 仅支持 VPK 或地图文件夹输入。");
                return 1;
            }

            return RunBossesVpk(resolvedOptions);
        }

        if (resolvedOptions.EntWatchOnly)
        {
            if (!isVpk)
            {
                Console.Error.WriteLine("--entwatch 仅支持 VPK 或地图文件夹输入。");
                return 1;
            }

            return RunEntWatchVpk(resolvedOptions);
        }

        return isVpk
            ? await RunVpkAsync(resolvedOptions)
            : await RunJsoncAsync(resolvedOptions);
    }

    private static async Task<int> RunJsoncAsync(Options options)
    {
        var text = await File.ReadAllTextAsync(options.Input);
        var (header, json) = TextHelper.SplitHeader(text);

        JsonObject root;

        try
        {
            root = JsonNode.Parse(json)?.AsObject() ?? throw new InvalidDataException("empty json");
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"不是有效的 jsonc（也不是 vpk）：{e.Message}");
            return 1;
        }

        var todo = new List<string>();

        foreach (var (_, value) in root)
        {
            if (value is JsonObject entry && entry["translation"] is JsonValue translation)
            {
                var source = translation.GetValue<string>();

                if (TextHelper.NeedsTranslation(source))
                {
                    todo.Add(source);
                }
            }
        }

        Console.WriteLine($"{root.Count} entries, {todo.Distinct(StringComparer.Ordinal).Count()} need translation");

        if (todo.Count == 0)
        {
            var changed = TextHelper.NormalizeAll(root);
            var outputPath = options.Output is not null && Directory.Exists(options.Output)
                ? Path.Combine(options.Output, Path.GetFileName(options.Input))
                : options.Output ?? options.Input;

            if (options.DryRun)
            {
                Console.WriteLine(changed ? "(dry run) 检测到可规范化的中文标点，未写入文件。" : "(dry run) 没有需要修改的内容。");
                return 0;
            }

            if (changed || Path.GetFullPath(outputPath) != Path.GetFullPath(options.Input))
            {
                if (Path.GetFullPath(outputPath) == Path.GetFullPath(options.Input) && !options.NoBackup)
                {
                    File.Copy(options.Input, options.Input + ".bak", overwrite: true);
                    Console.WriteLine($"Backup: {options.Input}.bak");
                }

                await TextHelper.WriteJsoncAsync(outputPath, header, root, Console.WriteLine);
                Console.WriteLine("已把中文标点替换为英文标点。");
            }
            else
            {
                Console.WriteLine("没有需要修改的内容。");
            }

            return 0;
        }

        var summary = await Translator.TranslateAllAsync(options, todo, log: Console.WriteLine);

        if (options.DryRun)
        {
            Console.WriteLine($"(dry run) {summary.Translated.Count} translated, {summary.Failed} failed, nothing written");
            return summary.Failed == 0 ? 0 : 2;
        }

        foreach (var (_, value) in root)
        {
            if (value is not JsonObject entry || entry["translation"] is not JsonValue translation)
            {
                continue;
            }

            var source = translation.GetValue<string>();
            var valueText = summary.Translated.TryGetValue(source, out var result)
                ? TextHelper.RestoreMarkup(source, result)
                : source;
            entry["translation"] = JsonValue.Create(TextHelper.NormalizePunctuation(valueText));
        }

        var output = options.Output is not null && Directory.Exists(options.Output)
            ? Path.Combine(options.Output, Path.GetFileName(options.Input))
            : options.Output ?? options.Input;

        if (Path.GetFullPath(output) == Path.GetFullPath(options.Input) && !options.NoBackup)
        {
            var backup = options.Input + ".bak";
            File.Copy(options.Input, backup, overwrite: true);
            Console.WriteLine($"Backup: {backup}");
        }

        await TextHelper.WriteJsoncAsync(output, header, root, Console.WriteLine);
        Console.WriteLine($"Done: {summary.Translated.Count - summary.Failed}/{summary.Translated.Count} translated, {summary.Failed} failed.");
        return summary.Failed == 0 ? 0 : 2;
    }

    private static async Task<int> RunVpkAsync(Options options)
    {
        Console.WriteLine("输入是 vpk，先按 VpkTrans 的规则提取英文文本 ...");

        MapExtraction extraction;

        try
        {
            extraction = MapExtractor.Extract(options.Input, Console.WriteLine);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("解析 vpk 失败：" + e.Message);
            return 1;
        }

        if (extraction.Entries.Count == 0)
        {
            Console.WriteLine("这个 vpk 里没有找到 say 文本。");
            return 0;
        }

        Console.WriteLine($"合并 {extraction.Sources} 个地图包，得到 {extraction.Entries.Count} 条文本");
        Console.WriteLine("  -> " + string.Join(", ", extraction.MapNames));

        var settings = AppSettings.Load();
        var repo = ResolveRepo(options, settings);
        var map = PathSafety.ValidateMapName(options.MapName ?? extraction.PrimaryName);

        if (repo is not null)
        {
            Console.WriteLine($"配置仓库: {repo}");
        }

        var authors = repo is null ? [] : ResolveAuthors(options);

        if (repo is not null && options.Author is null && authors.Length == 0 && !RepoWriter.IsExistingMap(repo, map))
        {
            var wid = SteamWorkshopService.TryExtractWorkshopId(options.Input);
            if (wid is not null)
            {
                Console.WriteLine($"仓库中尚无地图 {map}，正在从创意工坊 ({wid}) 自动查询作者64位id ...");
                var lookup = await SteamWorkshopService.FetchAuthorsAsync(wid);
                if (lookup.Authors.Length > 0)
                {
                    authors = lookup.Authors;
                    Console.WriteLine($"  √ 自动获取作者64位id [{lookup.Source}]: {string.Join(", ", authors)}");
                }
                else if (!string.IsNullOrWhiteSpace(lookup.Error))
                {
                    Console.WriteLine($"  ! 自动查询作者64位id失败（已跳过）: {lookup.Error}");
                }
            }
        }

        var todo = extraction.Entries.Select(x => x.Value).Where(TextHelper.NeedsTranslation).ToList();
        var summary = await Translator.TranslateAllAsync(options, todo, log: Console.WriteLine);

        var root = new JsonObject();

        foreach (var (key, value) in extraction.Entries)
        {
            var text = summary.Translated.TryGetValue(value, out var zh) ? zh : value;
            root[key] = new JsonObject { ["translation"] = TextHelper.NormalizePunctuation(text) };
        }

        if (options.DryRun)
        {
            Console.WriteLine($"(dry run) map={map}, {summary.Translated.Count - summary.Failed}/{summary.Translated.Count} translated, nothing written");
            return summary.Failed == 0 ? 0 : 2;
        }

        if (repo is not null)
        {
            Console.WriteLine();
            Console.WriteLine("写入配置仓库 ...");
            RepoWriter.Write(repo, map, root, TextHelper.Header(), authors, settings.MapsDefaults, settings.RewardsDefaults, log: Console.WriteLine, cfgOverrides: settings.MapCfgDefaults);
        }
        else
        {
            string outputPath;

            if (options.Output is null)
            {
                outputPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), map + ".jsonc");
            }
            else if (options.Output.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase))
            {
                outputPath = options.Output;
            }
            else
            {
                outputPath = Path.Combine(options.Output, map + ".jsonc");
            }

            await TextHelper.WriteJsoncAsync(outputPath, TextHelper.Header(), root, Console.WriteLine);
        }

        Console.WriteLine($"Done: {summary.Translated.Count - summary.Failed}/{summary.Translated.Count} translated, {summary.Failed} failed.");
        return summary.Failed == 0 ? 0 : 2;
    }

    private static async Task<int> RunUnpackEntitiesAsync(Options options)
    {
        try
        {
            var res = await EntityUnpacker.UnpackToDirectoryAsync(options.Input, options.Output, Console.WriteLine);
            Console.WriteLine($"已解包实体至: {res.OutputDirectory}（{res.MapPackages} 个地图包 / {res.LumpCount} 个实体块 / {res.EntityCount} 个实体）");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("解包地图实体失败：" + e.Message);
            return 1;
        }
    }

    private static int RunBossesVpk(Options options)
    {
        BossExtractionResult res;
        try
        {
            res = BossExtractor.ExtractFromVpk(options.Input, options.MapName, Console.WriteLine);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("解析 VPK Boss 实体失败：" + e.Message);
            return 1;
        }

        var map = PathSafety.ValidateMapName(options.MapName ?? res.MapName);
        var jsonc = RepoWriter.BuildBosses(res.Config);
        var backupCnt = res.Config.Counters.Count(c => !string.IsNullOrWhiteSpace(c.Backup));
        var massCnt = res.Config.Counters.Count(c => string.IsNullOrWhiteSpace(c.Backup) && !string.IsNullOrWhiteSpace(c.Mass));
        Console.WriteLine($"地图: {map}（实体 {res.EntityCount}）| Counters={res.Config.Counters.Count} (backup={backupCnt}, mass={massCnt}) | Breakables={res.Config.Breakables.Count} | Monsters={res.Config.Monsters.Count} | Proxy={res.Config.Proxy}");
        if (res.HasPointScript && res.Config.Counters.Count == 0)
        {
            Console.WriteLine("提示: 检测到地图含 point_script/logic_script 且无常规 Counter，可能需要手动启用 Proxy: true。");
        }

        if (options.DryRun)
        {
            Console.WriteLine("(dry run) 未写入文件。");
            return 0;
        }

        string outPath;
        if (options.Output is not null)
        {
            outPath = Directory.Exists(options.Output)
                ? Path.Combine(options.Output, map + ".jsonc")
                : options.Output;
        }
        else
        {
            var settings = AppSettings.Load();
            var repo = ResolveRepo(options, settings);
            outPath = repo is not null
                ? Path.Combine(repo, "sharp", "configs", "bosses", map + ".jsonc")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), map + ".jsonc");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        File.WriteAllText(outPath, jsonc.Replace("\r\n", "\n"), new System.Text.UTF8Encoding(false));
        Console.WriteLine($"已生成 Boss 配置: {outPath}");
        return 0;
    }

    private static int RunEntWatchVpk(Options options)
    {
        EntWatchExtractionResult res;
        try
        {
            res = EntWatchExtractor.ExtractFromVpk(options.Input, options.MapName, Console.WriteLine, options.IncludePrimaryWeapons);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("解析 VPK 神器实体失败：" + e.Message);
            return 1;
        }

        var map = PathSafety.ValidateMapName(options.MapName ?? res.MapName).ToLowerInvariant();
        var jsonc = EntWatchExtractor.BuildJsonc(res.Items);
        var hmCnt = res.Items.Count(x => x.Team == 3);
        var zmCnt = res.Items.Count(x => x.Team == 2);
        var abCnt = res.Items.Sum(x => x.Abilities.Count);
        var p0 = res.ValidationIssues.Count(i => i.Severity == "P0");
        var p1 = res.ValidationIssues.Count(i => i.Severity == "P1");
        var p2 = res.ValidationIssues.Count(i => i.Severity == "P2");

        Console.WriteLine($"地图: {map}（实体 {res.EntityCount}）| 神器={res.Items.Count} (人类={hmCnt}, 僵尸={zmCnt}) | 技能={abCnt} | CI校验: P0={p0}, P1={p1}, P2={p2}"
            + (res.SkippedPrimaryCount > 0 ? $" | 已跳过主武器={res.SkippedPrimaryCount}" : string.Empty));
        if (res.HasPointScript)
        {
            Console.WriteLine("提示: 检测到地图含 point_script/logic_script，部分脚本托管的冷却/次数建议人工核对。");
        }
        foreach (var iss in res.ValidationIssues.Take(10))
        {
            Console.WriteLine($"  [{iss.Severity}][{iss.Code}] {iss.Subject}: {iss.Detail}");
        }

        if (options.DryRun)
        {
            Console.WriteLine("(dry run) 未写入文件。");
            return p0 > 0 ? 2 : 0;
        }

        string outPath;
        if (options.Output is not null)
        {
            outPath = Directory.Exists(options.Output)
                ? Path.Combine(options.Output, map + ".jsonc")
                : options.Output;
        }
        else
        {
            outPath = RepoWriter.GetEntWatchDesktopPath(map);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        File.WriteAllText(outPath, jsonc.Replace("\r\n", "\n"), new System.Text.UTF8Encoding(false));
        Console.WriteLine(options.Output is null
            ? $"已生成 EntWatch v28 配置到桌面（不写入仓库）: {outPath}"
            : $"已生成 EntWatch v28 配置: {outPath}");
        return p0 > 0 ? 2 : 0;
    }

    private static int RunAuditEntWatch(Options options)
    {
        var cfgPath = options.AuditEntWatchPath!;
        if (!File.Exists(cfgPath))
        {
            Console.Error.WriteLine($"找不到 EntWatch 配置文件: {cfgPath}");
            return 1;
        }

        var rawBytes = File.ReadAllBytes(cfgPath);
        var rawText = System.Text.Encoding.UTF8.GetString(rawBytes);
        var issues = EntWatchExtractor.ValidateJsonc(rawText, rawBytes);

        // If a VPK or folder was also passed as positional Input (different from cfgPath), cross-audit against VPK!
        if (!string.Equals(Path.GetFullPath(options.Input), Path.GetFullPath(cfgPath), StringComparison.OrdinalIgnoreCase))
        {
            var (resolved, _, isVpk) = MapExtractor.ResolveInputPath(options.Input);
            if (isVpk && resolved is not null)
            {
                try
                {
                    var (_, parsedItems) = EntWatchExtractor.ParseJsonc(rawText);
                    var vpkAudit = EntWatchExtractor.AuditAgainstVpk(parsedItems, resolved, options.MapName, Console.WriteLine, options.IncludePrimaryWeapons);
                    // Merge VPK-specific LUMP_* issues (avoid duplicating CI issues)
                    foreach (var vi in vpkAudit.Issues.Where(x => x.Code.StartsWith("LUMP_", StringComparison.Ordinal)))
                    {
                        issues.Add(vi);
                    }
                    Console.WriteLine($"已对照 VPK {vpkAudit.MapName}（{vpkAudit.EntityCount} 个实体）完成交叉校验。");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"VPK 交叉校验失败: {ex.Message}");
                }
            }
        }

        var p0 = issues.Count(i => i.Severity == "P0");
        var p1 = issues.Count(i => i.Severity == "P1");
        var p2 = issues.Count(i => i.Severity == "P2");
        Console.WriteLine($"EntWatch v28 校验结果 ({Path.GetFileName(cfgPath)}): 共 {issues.Count} 处（P0={p0}, P1={p1}, P2={p2}）");
        foreach (var iss in issues)
        {
            Console.WriteLine($"  [{iss.Severity}][{iss.Code}] {iss.Subject}: {iss.Detail}");
        }
        return p0 > 0 ? 2 : 0;
    }

    private static string? ResolveRepo(Options options, AppSettings settings)
    {
        if (options.Repo is not null)
        {
            if (RepoWriter.IsValid(options.Repo))
            {
                return Path.GetFullPath(options.Repo);
            }

            Console.Error.WriteLine($"× 不是有效的配置仓库（需要同时有 sharp\\configs 和 csgo\\cfg\\map-configs）: {options.Repo}");
            return null;
        }

        var effectiveRepo = settings.GetEffectiveRepo();
        if (effectiveRepo is not null && RepoWriter.IsValid(effectiveRepo))
        {
            return effectiveRepo;
        }

        return null;
    }

    private static long[] ResolveAuthors(Options options)
    {
        if (options.Author is not null)
        {
            var parsed = TextHelper.ParseAuthors(options.Author);

            if (parsed is null)
            {
                Console.Error.WriteLine("× --author 不是合法的作者64位id，已跳过作者填写");
                return [];
            }

            return parsed;
        }

        return [];
    }

    private static void Usage()
    {
        Console.WriteLine("""
            VpkToConfigs v2.3.3 (GUI + CLI)
            直接双击运行启动图形界面；或传入命令行参数进入 CLI 模式：

            Usage: VpkToConfigs.exe <file.jsonc | xxx_dir.vpk | folder> [output] [options]

              --cli                      强制使用命令行模式
              --unpack                   按 VpkEntities 格式解包 VPK 全部实体块至桌面 <vpk名> 目录（可传 output 指定根目录）
              --bosses                   从 VPK 智能提取 Boss 配置并输出 bosses/<map>.jsonc（支持 --dry）
              --entwatch                 从 VPK 智能提取 EntWatch v28 神器配置并生成到桌面（默认忽略主武器，支持 --dry）
              --include-primary          配合 --entwatch / --audit-entwatch 读取主武器 (slot=0，默认关闭)
              --audit-entwatch <jsonc>   按 v28 CI 规范校验指定神器配置（若同时传入 VPK 则交叉核验实体）
              --provider <name>          auto (default) | bing | youdao | baidu | tencent | mymemory | openai
              --appid <id>        baidu appid (env BAIDU_APPID)
              --secret <key>      baidu secret key (env BAIDU_SECRET)
              --secret-id <id>    tencent secret id (env TENCENT_SECRET_ID)
              --secret-key <key>  tencent secret key (env TENCENT_SECRET_KEY)
              --region <name>     tencent region (default ap-guangzhou)
              --key <api-key>     openai provider key (env VPKTRANSLATE_KEY)
              --endpoint <url>    openai compatible endpoint (default https://api.deepseek.com/v1)
              --model <name>      model for openai provider (default deepseek-chat)
              --lang <code>       target language (default zh-CN)
              --email <address>   mymemory contact email
              --repo <path>       cs2\2001 repository root
              --author <ids>      author SteamID64, comma separated
              --map <name>        override the map name taken from the vpk
              --delay <ms>        delay between requests (default 250)
              --dry               translate but do not write files
              --no-backup         do not create <file>.bak when writing in place
              --quiet             do not print every translated line
            """);
    }
}
