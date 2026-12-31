using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VpkToConfigs.Core;

internal sealed class WorkshopMapInfo
{
    public required string FolderPath { get; init; }
    public required string FolderName { get; init; }
    public required string VpkPath { get; init; }
    public required string Title { get; init; }
    public bool HasPublishTitle { get; init; }
    public long PublishTimeUnix { get; init; }
    public string PublishTimeText { get; init; } = string.Empty;

    public string Subtitle => string.IsNullOrWhiteSpace(PublishTimeText)
        ? FolderName
        : $"{FolderName}  ·  {PublishTimeText}";
}

internal sealed class MapExtraction
{
    public required string PrimaryName { get; init; }
    public required int Sources { get; init; }
    public required List<string> MapNames { get; init; }
    public required List<KeyValuePair<string, string>> Entries { get; init; }
}

internal sealed class MapsEntryDefaults
{
    private static readonly Regex CertainTimesRangeRegex = new(@"^\s*(-?\d+)\s*[-~～到至]\s*(-?\d+)\s*$", RegexOptions.Compiled);

    public bool Admin { get; set; }
    public string CertainTimes { get; set; } = "-1";
    public int Cooldown { get; set; } = 100;
    public bool Nomination { get; set; } = true;
    public int Price { get; set; } = 300;
    public int RequiredOnline { get; set; } = 600;
    public int RequiredPlayers { get; set; } = -1;

    public static int[] ExpandCertainTimesRange(int start, int end)
    {
        if (start < 0 || end < 0)
        {
            return [-1];
        }

        start = Math.Clamp(start, 0, 23);
        end = Math.Clamp(end, 0, 23);

        var list = new List<int>();
        if (start <= end)
        {
            for (var h = start; h <= end; h++)
            {
                list.Add(h);
            }
        }
        else
        {
            for (var h = start; h <= 23; h++)
            {
                list.Add(h);
            }

            for (var h = 0; h <= end; h++)
            {
                list.Add(h);
            }
        }

        return [.. list];
    }

    public static string FormatCertainTimesRange(string? startText, string? endText)
    {
        var sRaw = startText?.Trim() ?? string.Empty;
        var eRaw = endText?.Trim() ?? string.Empty;

        var hasStart = int.TryParse(sRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start);
        var hasEnd = int.TryParse(eRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var end);

        if ((!hasStart && !hasEnd) || (hasStart && start < 0) || (hasEnd && end < 0))
        {
            return "-1";
        }

        if (hasStart && hasEnd)
        {
            start = Math.Clamp(start, 0, 23);
            end = Math.Clamp(end, 0, 23);
            return $"{start}-{end}";
        }

        var single = Math.Clamp(hasStart ? start : end, 0, 23);
        return $"{single}-{single}";
    }

    public int[] ParseCertainTimes()
    {
        if (string.IsNullOrWhiteSpace(CertainTimes))
        {
            return [-1];
        }

        var trimmed = CertainTimes.Trim();
        var rangeMatch = CertainTimesRangeRegex.Match(trimmed);
        if (rangeMatch.Success
            && int.TryParse(rangeMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start)
            && int.TryParse(rangeMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var end))
        {
            return ExpandCertainTimesRange(start, end);
        }

        var parts = trimmed.Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
        var list = new List<int>();

        foreach (var part in parts)
        {
            if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
            {
                list.Add(val);
            }
        }

        return list.Count > 0 ? [.. list] : [-1];
    }

    public bool TryGetCertainTimesRange(out int start, out int end)
    {
        var arr = ParseCertainTimes();
        if (arr.Length == 0 || arr.Any(x => x < 0))
        {
            start = -1;
            end = -1;
            return false;
        }

        start = Math.Clamp(arr[0], 0, 23);
        end = Math.Clamp(arr[^1], 0, 23);
        return true;
    }

    public string DescribeCertainTimes()
    {
        var arr = ParseCertainTimes();
        if (arr.Length == 0 || arr.Any(x => x < 0))
        {
            return "全天不限 [-1]";
        }

        if (arr.Length == 1)
        {
            return $"仅 {arr[0]}点（共 1 小时）";
        }

        var first = arr[0];
        var last = arr[^1];
        return first <= last
            ? $"{first}点 ~ {last}点（共 {arr.Length} 小时）"
            : $"{first}点 ~ 次日{last}点（共 {arr.Length} 小时）";
    }

    public MapsEntryDefaults Clone() => new()
    {
        Admin = Admin,
        CertainTimes = CertainTimes,
        Cooldown = Cooldown,
        Nomination = Nomination,
        Price = Price,
        RequiredOnline = RequiredOnline,
        RequiredPlayers = RequiredPlayers,
    };
}

internal sealed class RewardDefaults
{
    public int StageCount { get; set; } = 1;
    public int RankPasses { get; set; } = 8;
    public int RankDamage { get; set; } = 18000;
    public double RankIntern { get; set; } = 0.4;
    public int EconPasses { get; set; } = 4;
    public int EconDamage { get; set; } = 24000;
    public double EconIntern { get; set; } = 0.32;

    public RewardDefaults Clone() => new()
    {
        StageCount = StageCount,
        RankPasses = RankPasses,
        RankDamage = RankDamage,
        RankIntern = RankIntern,
        EconPasses = EconPasses,
        EconDamage = EconDamage,
        EconIntern = EconIntern,
    };
}

internal sealed class RewardStageRow : INotifyPropertyChanged
{
    private int stage;
    private int rankPasses = 8;
    private int rankDamage = 18000;
    private double rankIntern = 0.4;
    private int econPasses = 4;
    private int econDamage = 24000;
    private double econIntern = 0.32;

    private string rankPassesText = "8";
    private string rankDamageText = "18000";
    private string rankInternText = "0.4";
    private string econPassesText = "4";
    private string econDamageText = "24000";
    private string econInternText = "0.32";

    public int Stage
    {
        get => stage;
        set { if (stage != value) { stage = value; OnPropertyChanged(); } }
    }

    public int RankPasses
    {
        get => rankPasses;
        set
        {
            if (rankPasses != value)
            {
                rankPasses = value;
                rankPassesText = value.ToString(CultureInfo.InvariantCulture);
                OnPropertyChanged();
                OnPropertyChanged(nameof(RankPassesText));
            }
        }
    }

    public string RankPassesText
    {
        get => rankPassesText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(rankPassesText, next, StringComparison.Ordinal)) return;
            rankPassesText = next;
            OnPropertyChanged();
            if (int.TryParse(next.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && rankPasses != parsed)
            {
                rankPasses = parsed;
                OnPropertyChanged(nameof(RankPasses));
            }
        }
    }

    public int RankDamage
    {
        get => rankDamage;
        set
        {
            if (rankDamage != value)
            {
                rankDamage = value;
                rankDamageText = value.ToString(CultureInfo.InvariantCulture);
                OnPropertyChanged();
                OnPropertyChanged(nameof(RankDamageText));
            }
        }
    }

    public string RankDamageText
    {
        get => rankDamageText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(rankDamageText, next, StringComparison.Ordinal)) return;
            rankDamageText = next;
            OnPropertyChanged();
            if (int.TryParse(next.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && rankDamage != parsed)
            {
                rankDamage = parsed;
                OnPropertyChanged(nameof(RankDamage));
            }
        }
    }

    public double RankIntern
    {
        get => rankIntern;
        set
        {
            if (Math.Abs(rankIntern - value) > 1e-9)
            {
                rankIntern = value;
                rankInternText = value.ToString(CultureInfo.InvariantCulture);
                OnPropertyChanged();
                OnPropertyChanged(nameof(RankInternText));
            }
        }
    }

    public string RankInternText
    {
        get => rankInternText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(rankInternText, next, StringComparison.Ordinal)) return;
            rankInternText = next;
            OnPropertyChanged();
            if (double.TryParse(next.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                && !double.IsNaN(parsed) && !double.IsInfinity(parsed)
                && Math.Abs(rankIntern - parsed) > 1e-9)
            {
                rankIntern = parsed;
                OnPropertyChanged(nameof(RankIntern));
            }
        }
    }

    public int EconPasses
    {
        get => econPasses;
        set
        {
            if (econPasses != value)
            {
                econPasses = value;
                econPassesText = value.ToString(CultureInfo.InvariantCulture);
                OnPropertyChanged();
                OnPropertyChanged(nameof(EconPassesText));
            }
        }
    }

    public string EconPassesText
    {
        get => econPassesText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(econPassesText, next, StringComparison.Ordinal)) return;
            econPassesText = next;
            OnPropertyChanged();
            if (int.TryParse(next.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && econPasses != parsed)
            {
                econPasses = parsed;
                OnPropertyChanged(nameof(EconPasses));
            }
        }
    }

    public int EconDamage
    {
        get => econDamage;
        set
        {
            if (econDamage != value)
            {
                econDamage = value;
                econDamageText = value.ToString(CultureInfo.InvariantCulture);
                OnPropertyChanged();
                OnPropertyChanged(nameof(EconDamageText));
            }
        }
    }

    public string EconDamageText
    {
        get => econDamageText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(econDamageText, next, StringComparison.Ordinal)) return;
            econDamageText = next;
            OnPropertyChanged();
            if (int.TryParse(next.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && econDamage != parsed)
            {
                econDamage = parsed;
                OnPropertyChanged(nameof(EconDamage));
            }
        }
    }

    public double EconIntern
    {
        get => econIntern;
        set
        {
            if (Math.Abs(econIntern - value) > 1e-9)
            {
                econIntern = value;
                econInternText = value.ToString(CultureInfo.InvariantCulture);
                OnPropertyChanged();
                OnPropertyChanged(nameof(EconInternText));
            }
        }
    }

    public string EconInternText
    {
        get => econInternText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(econInternText, next, StringComparison.Ordinal)) return;
            econInternText = next;
            OnPropertyChanged();
            if (double.TryParse(next.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                && !double.IsNaN(parsed) && !double.IsInfinity(parsed)
                && Math.Abs(econIntern - parsed) > 1e-9)
            {
                econIntern = parsed;
                OnPropertyChanged(nameof(EconIntern));
            }
        }
    }

    public void NormalizeTexts()
    {
        var rp = rankPasses.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(rankPassesText, rp, StringComparison.Ordinal)) { rankPassesText = rp; OnPropertyChanged(nameof(RankPassesText)); }
        var rd = rankDamage.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(rankDamageText, rd, StringComparison.Ordinal)) { rankDamageText = rd; OnPropertyChanged(nameof(RankDamageText)); }
        var ri = rankIntern.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(rankInternText, ri, StringComparison.Ordinal)) { rankInternText = ri; OnPropertyChanged(nameof(RankInternText)); }
        var ep = econPasses.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(econPassesText, ep, StringComparison.Ordinal)) { econPassesText = ep; OnPropertyChanged(nameof(EconPassesText)); }
        var ed = econDamage.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(econDamageText, ed, StringComparison.Ordinal)) { econDamageText = ed; OnPropertyChanged(nameof(EconDamageText)); }
        var ei = econIntern.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(econInternText, ei, StringComparison.Ordinal)) { econInternText = ei; OnPropertyChanged(nameof(EconInternText)); }
    }

    public static RewardStageRow FromDefaults(int stageNumber, RewardDefaults defaults) => new()
    {
        Stage = stageNumber,
        RankPasses = defaults.RankPasses,
        RankDamage = defaults.RankDamage,
        RankIntern = defaults.RankIntern,
        EconPasses = defaults.EconPasses,
        EconDamage = defaults.EconDamage,
        EconIntern = defaults.EconIntern,
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal sealed class BossCounterRow : INotifyPropertyChanged
{
    private string display = string.Empty;
    private string iterator = string.Empty;
    private string hitbox = string.Empty;
    private string counter = string.Empty;
    private string backup = string.Empty;
    private string mass = string.Empty;
    private string stages = string.Empty;
    private bool increase;
    private bool reverse;

    public string Display { get => display; set => SetField(ref display, value ?? string.Empty); }
    public string Iterator { get => iterator; set => SetField(ref iterator, value ?? string.Empty); }
    public string Hitbox { get => hitbox; set => SetField(ref hitbox, value ?? string.Empty); }
    public string Counter { get => counter; set => SetField(ref counter, value ?? string.Empty); }
    public string Backup { get => backup; set => SetField(ref backup, value ?? string.Empty); }
    public string Mass { get => mass; set => SetField(ref mass, value ?? string.Empty); }
    public string Stages { get => stages; set => SetField(ref stages, value ?? string.Empty); }
    public bool Increase { get => increase; set => SetField(ref increase, value); }
    public bool Reverse { get => reverse; set => SetField(ref reverse, value); }
    /// <summary>Optional HammerUniqueId captured from VPK extraction (not serialized into Counters JSON).</summary>
    public string HammerId { get; set; } = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T val, [CallerMemberName] string? prop = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, val))
        {
            field = val;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
        }
    }
}

internal sealed class BossBreakableRow : INotifyPropertyChanged
{
    private string display = string.Empty;
    private string target = string.Empty;
    private string hitbox = string.Empty;
    private string count = string.Empty;
    private string stages = string.Empty;

    public string Display { get => display; set => SetField(ref display, value ?? string.Empty); }
    public string Target { get => target; set => SetField(ref target, value ?? string.Empty); }
    public string Hitbox { get => hitbox; set => SetField(ref hitbox, value ?? string.Empty); }
    public string Count { get => count; set => SetField(ref count, value ?? string.Empty); }
    public string Stages { get => stages; set => SetField(ref stages, value ?? string.Empty); }
    /// <summary>Optional HammerUniqueId captured from VPK extraction (not serialized into Breakables JSON).</summary>
    public string HammerId { get; set; } = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T val, [CallerMemberName] string? prop = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, val))
        {
            field = val;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
        }
    }
}

internal sealed class BossMonsterRow : INotifyPropertyChanged
{
    private string display = string.Empty;
    private string identity = string.Empty;

    public string Display { get => display; set => SetField(ref display, value ?? string.Empty); }
    public string Identity { get => identity; set => SetField(ref identity, value ?? string.Empty); }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T val, [CallerMemberName] string? prop = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, val))
        {
            field = val;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
        }
    }
}

internal sealed class BossConfigData
{
    public bool Proxy { get; set; }
    public List<BossCounterRow> Counters { get; init; } = [];
    public List<BossBreakableRow> Breakables { get; init; } = [];
    public List<BossMonsterRow> Monsters { get; init; } = [];

    public bool HasAnyContent => Proxy || Counters.Count > 0 || Breakables.Count > 0 || Monsters.Count > 0;
}

internal sealed class EntWatchAbilityRow : INotifyPropertyChanged
{
    private string tag = string.Empty;
    private string type = "button";
    private string ev = "OnPressed";
    private string hammerId = string.Empty;
    private string measure = string.Empty;
    private string container = string.Empty;
    private int mode = 2;
    private string modeText = "2";
    private string cooldown = string.Empty;
    private string maxUses = string.Empty;
    private bool message = true;

    public string Tag { get => tag; set => SetField(ref tag, value ?? string.Empty); }
    public string Type { get => type; set => SetField(ref type, value ?? "button"); }
    public string Event { get => ev; set => SetField(ref ev, value ?? "OnPressed"); }
    public string HammerId { get => hammerId; set => SetField(ref hammerId, value ?? string.Empty); }
    public string Measure { get => measure; set => SetField(ref measure, value ?? string.Empty); }
    public string Container { get => container; set => SetField(ref container, value ?? string.Empty); }

    public int Mode
    {
        get => mode;
        set
        {
            if (mode != value)
            {
                mode = value;
                modeText = value.ToString(CultureInfo.InvariantCulture);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Mode)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ModeText)));
            }
        }
    }

    public string ModeText
    {
        get => modeText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(modeText, next, StringComparison.Ordinal)) return;
            modeText = next;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ModeText)));
            if (int.TryParse(next.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && mode != parsed)
            {
                mode = parsed;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Mode)));
            }
        }
    }

    public void NormalizeTexts()
    {
        var mt = mode.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(modeText, mt, StringComparison.Ordinal))
        {
            modeText = mt;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ModeText)));
        }
    }

    public string Cooldown { get => cooldown; set => SetField(ref cooldown, value ?? string.Empty); }
    public string MaxUses { get => maxUses; set => SetField(ref maxUses, value ?? string.Empty); }
    public bool Message { get => message; set => SetField(ref message, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T val, [CallerMemberName] string? prop = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, val))
        {
            field = val;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
        }
    }
}

internal sealed class EntWatchItemRow : INotifyPropertyChanged
{
    private string name = string.Empty;
    private string shortName = string.Empty;
    private string weaponId = string.Empty;
    private int team = 3;
    private int slot = 1;
    private int count = 1;
    private string teamText = "3";
    private string slotText = "1";
    private string countText = "1";
    private bool ui = true;
    private bool disabled;
    private bool? prerequisite;
    private string triggers = string.Empty;
    private string hitboxes = string.Empty;

    public string Name { get => name; set => SetField(ref name, value ?? string.Empty); }
    public string ShortName { get => shortName; set => SetField(ref shortName, value ?? string.Empty); }
    public string WeaponId { get => weaponId; set => SetField(ref weaponId, value ?? string.Empty); }

    public int Team
    {
        get => team;
        set
        {
            if (team != value)
            {
                team = value;
                teamText = value.ToString(CultureInfo.InvariantCulture);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Team)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TeamText)));
            }
        }
    }

    public string TeamText
    {
        get => teamText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(teamText, next, StringComparison.Ordinal)) return;
            teamText = next;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TeamText)));
            if (int.TryParse(next.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && team != parsed)
            {
                team = parsed;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Team)));
            }
        }
    }

    public int Slot
    {
        get => slot;
        set
        {
            if (slot != value)
            {
                slot = value;
                slotText = value.ToString(CultureInfo.InvariantCulture);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Slot)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SlotText)));
            }
        }
    }

    public string SlotText
    {
        get => slotText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(slotText, next, StringComparison.Ordinal)) return;
            slotText = next;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SlotText)));
            if (int.TryParse(next.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && slot != parsed)
            {
                slot = parsed;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Slot)));
            }
        }
    }

    public int Count
    {
        get => count;
        set
        {
            var clamped = Math.Clamp(value, 1, 32);
            if (count != clamped)
            {
                count = clamped;
                countText = clamped.ToString(CultureInfo.InvariantCulture);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountText)));
            }
        }
    }

    public string CountText
    {
        get => countText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(countText, next, StringComparison.Ordinal)) return;
            countText = next;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountText)));
            if (int.TryParse(next.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                var clamped = Math.Clamp(parsed, 1, 32);
                if (count != clamped)
                {
                    count = clamped;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
                }
            }
        }
    }

    public void NormalizeTexts()
    {
        var tt = team.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(teamText, tt, StringComparison.Ordinal)) { teamText = tt; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TeamText))); }
        var st = slot.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(slotText, st, StringComparison.Ordinal)) { slotText = st; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SlotText))); }
        var ct = count.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(countText, ct, StringComparison.Ordinal)) { countText = ct; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountText))); }
    }

    public bool Ui { get => ui; set => SetField(ref ui, value); }
    public bool Disabled { get => disabled; set => SetField(ref disabled, value); }

    public bool? Prerequisite
    {
        get => prerequisite;
        set
        {
            if (prerequisite != value)
            {
                prerequisite = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Prerequisite)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NoPrerequisite)));
            }
        }
    }

    public bool NoPrerequisite
    {
        get => prerequisite == false;
        set => Prerequisite = value ? false : null;
    }

    public string Triggers { get => triggers; set => SetField(ref triggers, value ?? string.Empty); }
    public string Hitboxes { get => hitboxes; set => SetField(ref hitboxes, value ?? string.Empty); }
    public ObservableCollection<EntWatchAbilityRow> Abilities { get; } = [];

    public int AbilityCount => Abilities.Count;

    public void NotifyAbilityCountChanged()
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AbilityCount)));

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T val, [CallerMemberName] string? prop = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, val))
        {
            field = val;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
        }
    }
}

internal sealed class MapCfgItem : INotifyPropertyChanged
{
    private string value;
    private string baselineValue = string.Empty;
    private bool hasExistingBaseline;

    public required string Category { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string Min { get; init; }
    public required string Max { get; init; }
    public required string ValueType { get; init; }
    public required string DefaultValue { get; init; }

    public required string BaselineValue
    {
        get => baselineValue;
        init => baselineValue = value;
    }

    public bool HasExistingBaseline
    {
        get => hasExistingBaseline;
        init => hasExistingBaseline = value;
    }

    public string RangeText => $"{Min} ~ {Max}";

    public bool IsModified => !string.Equals(value, baselineValue, StringComparison.Ordinal);

    public bool IsDifferentFromDefault => !string.Equals(value, DefaultValue, StringComparison.Ordinal);

    public string StatusText => IsModified ? "已修改" : "未修改";

    public string StatusToolTip => hasExistingBaseline
        ? $"仓库现存值: {baselineValue}（v26 默认: {DefaultValue}）"
        : !string.Equals(baselineValue, DefaultValue, StringComparison.Ordinal)
            ? $"默认配置值: {baselineValue}（v26 模板默认: {DefaultValue}）"
            : $"v26 默认值: {DefaultValue}";

    public void SetBaseline(string newBaseline, bool isExistingBaseline)
    {
        var cleaned = (newBaseline ?? string.Empty).Trim();
        if (string.Equals(baselineValue, cleaned, StringComparison.Ordinal) && hasExistingBaseline == isExistingBaseline)
        {
            return;
        }

        baselineValue = cleaned;
        hasExistingBaseline = isExistingBaseline;
        OnPropertyChanged(nameof(BaselineValue));
        OnPropertyChanged(nameof(HasExistingBaseline));
        OnPropertyChanged(nameof(IsModified));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusToolTip));
    }

    public string Value
    {
        get => value;
        set
        {
            var cleaned = (value ?? string.Empty).Trim();
            if (string.Equals(this.value, cleaned, StringComparison.Ordinal))
            {
                return;
            }

            this.value = cleaned;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsModified));
            OnPropertyChanged(nameof(IsDifferentFromDefault));
            OnPropertyChanged(nameof(StatusText));
        }
    }

    public MapCfgItem(string initialValue)
    {
        value = initialValue;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal sealed class WriteSelection
{
    public bool WriteCfg { get; set; } = true;
    public bool WriteRewards { get; set; } = true;
    public bool WriteTranslations { get; set; } = true;
    public bool WriteBosses { get; set; } = true;
    public bool WriteMapsJson { get; set; } = true;
    public bool WriteMappersJson { get; set; } = true;
}

internal sealed class ThemeSettings
{
    /// <summary>"Dark", "Light", or "Custom"</summary>
    public string Mode { get; set; } = "Dark";
    public string CustomWindowBg { get; set; } = "#0F172A";
    public string CustomCardBg { get; set; } = "#1E293B";
    public string CustomInputBg { get; set; } = "#0B1220";
    public string CustomAccent { get; set; } = "#3B82F6";
    public string CustomText { get; set; } = "#F8FAFC";

    public ThemeSettings Clone() => new()
    {
        Mode = Mode,
        CustomWindowBg = CustomWindowBg,
        CustomCardBg = CustomCardBg,
        CustomInputBg = CustomInputBg,
        CustomAccent = CustomAccent,
        CustomText = CustomText,
    };
}

internal sealed class ProxySettings
{
    /// <summary>"System", "None", or "Custom"</summary>
    public string Mode { get; set; } = "System";
    /// <summary>"http" or "socks5"</summary>
    public string Protocol { get; set; } = "http";
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 7890;

    public string BuildUrl()
    {
        var rawProto = string.IsNullOrWhiteSpace(Protocol) ? "http" : Protocol.Trim().TrimEnd(':', '/').ToLowerInvariant();
        var proto = rawProto is "socks5" or "socks5h" ? "socks5" : "http";
        var host = string.IsNullOrWhiteSpace(Host) ? "127.0.0.1" : Host.Trim();
        var port = Math.Clamp(Port, 1, 65535);
        return $"{proto}://{host}:{port}";
    }

    public ProxySettings Clone() => new()
    {
        Mode = Mode,
        Protocol = Protocol,
        Host = Host,
        Port = Port,
    };
}

internal sealed class GitHubSettings
{
    public string? TokenEncrypted { get; set; }
    public string? Username { get; set; }
    public string? DisplayName { get; set; }
    public string? Email { get; set; }
    public string? BaseOwner { get; set; }
    public string? BaseRepo { get; set; }
    public string BaseBranch { get; set; } = "master";
    public string? HeadOwner { get; set; }
    public string? HeadRepo { get; set; }
    public bool AutoCreateBranch { get; set; } = true;
    public bool SwitchBackAfterPush { get; set; } = true;
    public bool AutoSyncOnStartup { get; set; } = true;
}

internal sealed class GitChangedFile : INotifyPropertyChanged
{
    private bool isSelected = true;

    public required string RelativePath { get; init; }
    public required string StatusCode { get; init; }
    public required string StatusLabel { get; init; }

    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (isSelected != value)
            {
                isSelected = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal sealed class AppSettings
{
    // Keep exact property name "Repo" for backward compatibility with existing config.json
    public string? Repo { get; set; }
    public string? LastWorkshopFolder { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }
    public string Provider { get; set; } = "auto";
    public string TargetLanguage { get; set; } = "zh-CN";
    public int DelayMs { get; set; } = 250;
    public string? BaiduAppId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BaiduSecret { get; set; }
    public string? BaiduSecretEncrypted { get; set; }
    public string? TencentSecretId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TencentSecretKey { get; set; }
    public string? TencentSecretKeyEncrypted { get; set; }
    public string TencentRegion { get; set; } = "ap-guangzhou";
    public string OpenAiEndpoint { get; set; } = "https://api.deepseek.com/v1";
    public string OpenAiModel { get; set; } = "deepseek-chat";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OpenAiKey { get; set; }
    public string? OpenAiKeyEncrypted { get; set; }
    public string? MyMemoryEmail { get; set; }

    public string? GetEffectiveRepo()
        => !string.IsNullOrWhiteSpace(Repo) ? Repo : Environment.GetEnvironmentVariable("VPKTRANSLATE_REPO");

    public string? GetEffectiveBaiduAppId()
        => !string.IsNullOrWhiteSpace(BaiduAppId) ? BaiduAppId : Environment.GetEnvironmentVariable("BAIDU_APPID");

    public string? GetEffectiveBaiduSecret()
        => SecretStore.Unprotect(BaiduSecretEncrypted)
           ?? (!string.IsNullOrWhiteSpace(BaiduSecret) ? BaiduSecret : null)
           ?? Environment.GetEnvironmentVariable("BAIDU_SECRET");

    public string? GetEffectiveTencentSecretId()
        => !string.IsNullOrWhiteSpace(TencentSecretId) ? TencentSecretId : Environment.GetEnvironmentVariable("TENCENT_SECRET_ID");

    public string? GetEffectiveTencentSecretKey()
        => SecretStore.Unprotect(TencentSecretKeyEncrypted)
           ?? (!string.IsNullOrWhiteSpace(TencentSecretKey) ? TencentSecretKey : null)
           ?? Environment.GetEnvironmentVariable("TENCENT_SECRET_KEY");

    public string? GetEffectiveOpenAiKey()
        => SecretStore.Unprotect(OpenAiKeyEncrypted)
           ?? (!string.IsNullOrWhiteSpace(OpenAiKey) ? OpenAiKey : null)
           ?? Environment.GetEnvironmentVariable("VPKTRANSLATE_KEY");
    public bool CreateBackup { get; set; }
    public bool AutoNormalizePunctuation { get; set; } = true;
    public bool AutoUnpackEntitiesToDesktop { get; set; } = true;
    public ThemeSettings Theme { get; set; } = new();
    public MapsEntryDefaults MapsDefaults { get; set; } = new();
    public int MapsDefaultsVersion { get; set; }
    public RewardDefaults RewardsDefaults { get; set; } = new();
    public Dictionary<string, string> MapCfgDefaults { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public GitHubSettings GitHub { get; set; } = new();
    public ProxySettings Proxy { get; set; } = new();

    public static string DataDir
        => Path.GetDirectoryName(Environment.ProcessPath)
           ?? AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string FilePath => Path.Combine(DataDir, "config.json");

    public static void MigrateLegacyAppData()
    {
        // 首次切换到便携目录时，若 exe 同目录尚无 config.json / cache.json，则从旧 LocalAppData 自动迁移一次
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var legacyDirs = new[]
            {
                Path.Combine(local, "VpkToConfigs"),
                Path.Combine(local, "VpkTransTranslate"),
            };

            foreach (var fileName in new[] { "config.json", "cache.json" })
            {
                var target = Path.Combine(DataDir, fileName);
                if (File.Exists(target))
                {
                    continue;
                }

                foreach (var oldDir in legacyDirs)
                {
                    var src = Path.Combine(oldDir, fileName);
                    if (File.Exists(src))
                    {
                        File.Copy(src, target, overwrite: false);
                        break;
                    }
                }
            }
        }
        catch
        {
            // migration is best effort
        }
    }

    public static AppSettings Load()
    {
        AppSettings settings;
        var loadedFromFile = false;

        try
        {
            if (File.Exists(FilePath))
            {
                settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
                loadedFromFile = true;
            }
            else
            {
                settings = new AppSettings { MapsDefaultsVersion = 2 };
            }
        }
        catch
        {
            settings = new AppSettings { MapsDefaultsVersion = 2 };
        }

        // Migrate legacy plaintext API secrets in config.json into Windows DPAPI encrypted fields.
        // Never pull environment variables into persisted settings fields (they are resolved at runtime via GetEffective*()).
        var migratedSecrets = false;
        if (!string.IsNullOrWhiteSpace(settings.BaiduSecret))
        {
            if (string.IsNullOrWhiteSpace(settings.BaiduSecretEncrypted))
            {
                var enc = SecretStore.Protect(settings.BaiduSecret);
                if (!string.IsNullOrWhiteSpace(enc))
                {
                    settings.BaiduSecretEncrypted = enc;
                    settings.BaiduSecret = null;
                    migratedSecrets = true;
                }
            }
            else
            {
                settings.BaiduSecret = null;
                migratedSecrets = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(settings.TencentSecretKey))
        {
            if (string.IsNullOrWhiteSpace(settings.TencentSecretKeyEncrypted))
            {
                var enc = SecretStore.Protect(settings.TencentSecretKey);
                if (!string.IsNullOrWhiteSpace(enc))
                {
                    settings.TencentSecretKeyEncrypted = enc;
                    settings.TencentSecretKey = null;
                    migratedSecrets = true;
                }
            }
            else
            {
                settings.TencentSecretKey = null;
                migratedSecrets = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(settings.OpenAiKey))
        {
            if (string.IsNullOrWhiteSpace(settings.OpenAiKeyEncrypted))
            {
                var enc = SecretStore.Protect(settings.OpenAiKey);
                if (!string.IsNullOrWhiteSpace(enc))
                {
                    settings.OpenAiKeyEncrypted = enc;
                    settings.OpenAiKey = null;
                    migratedSecrets = true;
                }
            }
            else
            {
                settings.OpenAiKey = null;
                migratedSecrets = true;
            }
        }

        settings.MapsDefaults ??= new MapsEntryDefaults();
        var needsSave = migratedSecrets;
        if (settings.MapsDefaultsVersion < 2)
        {
            if (settings.MapsDefaults.RequiredOnline == -1)
            {
                settings.MapsDefaults.RequiredOnline = 600;
            }

            settings.MapsDefaultsVersion = 2;
            needsSave = true;
        }

        settings.RewardsDefaults ??= new RewardDefaults();
        settings.MapCfgDefaults ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        settings.Theme ??= new ThemeSettings();
        settings.GitHub ??= new GitHubSettings();
        settings.Proxy ??= new ProxySettings();

        if (loadedFromFile && needsSave)
        {
            settings.Save();
        }

        if (string.IsNullOrWhiteSpace(settings.Theme.Mode))
        {
            settings.Theme.Mode = "Dark";
        }

        if (string.IsNullOrWhiteSpace(settings.Provider))
        {
            settings.Provider = "auto";
        }

        if (string.IsNullOrWhiteSpace(settings.TargetLanguage))
        {
            settings.TargetLanguage = "zh-CN";
        }

        if (string.IsNullOrWhiteSpace(settings.TencentRegion))
        {
            settings.TencentRegion = "ap-guangzhou";
        }

        if (string.IsNullOrWhiteSpace(settings.OpenAiEndpoint))
        {
            settings.OpenAiEndpoint = "https://api.deepseek.com/v1";
        }

        if (string.IsNullOrWhiteSpace(settings.OpenAiModel))
        {
            settings.OpenAiModel = "deepseek-chat";
        }

        return settings;
    }

    public void Save()
    {
        try
        {
            // Ensure legacy plaintext secret properties are never written when encrypted counterparts exist
            if (!string.IsNullOrWhiteSpace(BaiduSecretEncrypted)) BaiduSecret = null;
            if (!string.IsNullOrWhiteSpace(TencentSecretKeyEncrypted)) TencentSecretKey = null;
            if (!string.IsNullOrWhiteSpace(OpenAiKeyEncrypted)) OpenAiKey = null;

            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            PathSafety.WriteAllTextAtomic(FilePath, json);
        }
        catch
        {
            // best effort
        }
    }

    public Options ToOptions(string input, string? output = null, string? mapName = null, string? author = null, bool writeToRepo = true)
        => new()
        {
            Input = input,
            Output = output,
            Provider = Provider,
            Key = GetEffectiveOpenAiKey(),
            Endpoint = OpenAiEndpoint,
            Model = OpenAiModel,
            TargetLanguage = TargetLanguage,
            Email = MyMemoryEmail,
            AppId = GetEffectiveBaiduAppId(),
            Secret = GetEffectiveBaiduSecret(),
            SecretId = GetEffectiveTencentSecretId(),
            SecretKey = GetEffectiveTencentSecretKey(),
            Region = TencentRegion,
            Repo = writeToRepo ? GetEffectiveRepo() : null,
            MapName = mapName,
            Author = author,
            DelayMs = Math.Max(0, DelayMs),
            NoBackup = !CreateBackup,
        };
}

internal sealed class Options
{
    public required string Input { get; init; }
    public string? Output { get; init; }
    public string Provider { get; init; } = "auto";
    public string? Key { get; init; }
    public string Endpoint { get; init; } = "https://api.deepseek.com/v1";
    public string Model { get; init; } = "deepseek-chat";
    public string TargetLanguage { get; init; } = "zh-CN";
    public string? Email { get; init; }
    public string? AppId { get; init; }
    public string? Secret { get; init; }
    public string? SecretId { get; init; }
    public string? SecretKey { get; init; }
    public string Region { get; init; } = "ap-guangzhou";
    public string? Repo { get; init; }
    public string? MapName { get; init; }
    public string? Author { get; init; }
    public bool Force { get; init; }
    public int DelayMs { get; init; } = 250;
    public bool DryRun { get; init; }
    public bool NoBackup { get; init; }
    public bool Quiet { get; init; }
    public bool BossesOnly { get; init; }
    public bool EntWatchOnly { get; init; }
    public bool IncludePrimaryWeapons { get; init; }
    public bool UnpackEntitiesOnly { get; init; }
    public string? AuditEntWatchPath { get; init; }

    public static Options? Parse(string[] args)
    {
        var positional = new List<string>();
        var provider = "auto";
        var key = Environment.GetEnvironmentVariable("VPKTRANSLATE_KEY");
        var endpoint = "https://api.deepseek.com/v1";
        var model = "deepseek-chat";
        var lang = "zh-CN";
        string? email = null;
        var appId = Environment.GetEnvironmentVariable("BAIDU_APPID");
        var secret = Environment.GetEnvironmentVariable("BAIDU_SECRET");
        var secretId = Environment.GetEnvironmentVariable("TENCENT_SECRET_ID");
        var secretKey = Environment.GetEnvironmentVariable("TENCENT_SECRET_KEY");
        var region = "ap-guangzhou";
        string? repo = Environment.GetEnvironmentVariable("VPKTRANSLATE_REPO");
        string? mapName = null;
        string? author = Environment.GetEnvironmentVariable("VPKTRANSLATE_AUTHOR");
        var force = false;
        var delay = 250;
        var dry = false;
        var noBackup = false;
        var quiet = false;
        var bossesOnly = false;
        var entWatchOnly = false;
        var includePrimaryWeapons = false;
        var unpackEntitiesOnly = false;
        string? auditEntWatchPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--cli":
                    break;
                case "--provider":
                    provider = args[++i].ToLowerInvariant();
                    break;
                case "--key":
                    key = args[++i];
                    break;
                case "--endpoint":
                    endpoint = args[++i];
                    break;
                case "--model":
                    model = args[++i];
                    break;
                case "--lang":
                    lang = args[++i];
                    break;
                case "--email":
                    email = args[++i];
                    break;
                case "--appid":
                    appId = args[++i];
                    break;
                case "--secret":
                    secret = args[++i];
                    break;
                case "--secret-id":
                    secretId = args[++i];
                    break;
                case "--secret-key":
                    secretKey = args[++i];
                    break;
                case "--region":
                    region = args[++i];
                    break;
                case "--map":
                    mapName = args[++i];
                    break;
                case "--repo":
                    repo = args[++i];
                    break;
                case "--author":
                    author = args[++i];
                    break;
                case "--force":
                    force = true;
                    break;
                case "--delay":
                    delay = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--dry":
                    dry = true;
                    break;
                case "--no-backup":
                    noBackup = true;
                    break;
                case "--quiet":
                    quiet = true;
                    break;
                case "--bosses":
                    bossesOnly = true;
                    break;
                case "--entwatch":
                    entWatchOnly = true;
                    break;
                case "--include-primary":
                    includePrimaryWeapons = true;
                    break;
                case "--unpack":
                    unpackEntitiesOnly = true;
                    break;
                case "--audit-entwatch":
                    auditEntWatchPath = args[++i];
                    break;
                default:
                    positional.Add(args[i]);
                    break;
            }
        }

        if (positional.Count == 0 && auditEntWatchPath is null)
        {
            return null;
        }

        return new Options
        {
            Input = positional.Count > 0 ? Path.GetFullPath(positional[0]) : Path.GetFullPath(auditEntWatchPath!),
            Output = positional.Count > 1 ? Path.GetFullPath(positional[1]) : null,
            Provider = provider,
            Key = key,
            Endpoint = endpoint,
            Model = model,
            TargetLanguage = lang,
            Email = email,
            AppId = appId,
            Secret = secret,
            SecretId = secretId,
            SecretKey = secretKey,
            Region = region,
            Repo = repo,
            MapName = mapName,
            Author = author,
            Force = force,
            DelayMs = delay,
            DryRun = dry,
            NoBackup = noBackup,
            Quiet = quiet,
            BossesOnly = bossesOnly,
            EntWatchOnly = entWatchOnly,
            IncludePrimaryWeapons = includePrimaryWeapons,
            UnpackEntitiesOnly = unpackEntitiesOnly,
            AuditEntWatchPath = auditEntWatchPath is not null ? Path.GetFullPath(auditEntWatchPath) : null,
        };
    }
}

internal enum TranslationRowStatus
{
    Pending,
    Skipped,
    Cached,
    Translated,
    Failed,
    Edited,
}

internal sealed class TranslationRow : INotifyPropertyChanged
{
    private string translation;
    private TranslationRowStatus status;
    private string provider = string.Empty;
    private bool isUserEditing = true;

    public int Index { get; init; }
    public required string Key { get; init; }
    public required string SourceValue { get; init; }
    public JsonObject? BackingNode { get; init; }

    public string Translation
    {
        get => translation;
        set
        {
            if (string.Equals(translation, value, StringComparison.Ordinal))
            {
                return;
            }

            translation = value;
            OnPropertyChanged();

            if (isUserEditing)
            {
                Status = TranslationRowStatus.Edited;
                Provider = "手动";
            }
        }
    }

    public TranslationRowStatus Status
    {
        get => status;
        set
        {
            if (status == value)
            {
                return;
            }

            status = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
        }
    }

    public string Provider
    {
        get => provider;
        set
        {
            if (string.Equals(provider, value, StringComparison.Ordinal))
            {
                return;
            }

            provider = value;
            OnPropertyChanged();
        }
    }

    public string StatusText => status switch
    {
        TranslationRowStatus.Pending => "待翻译",
        TranslationRowStatus.Skipped => "已跳过",
        TranslationRowStatus.Cached => "缓存复用",
        TranslationRowStatus.Translated => "已翻译",
        TranslationRowStatus.Failed => "失败",
        TranslationRowStatus.Edited => "已手动修改",
        _ => string.Empty,
    };

    public TranslationRow(string initialTranslation, TranslationRowStatus initialStatus)
    {
        translation = initialTranslation;
        status = initialStatus;
    }

    public void SetTranslatedProgrammatically(string value, TranslationRowStatus newStatus, string usedProvider)
    {
        isUserEditing = false;
        try
        {
            Translation = value;
            Status = newStatus;
            Provider = usedProvider;
        }
        finally
        {
            isUserEditing = true;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal sealed class TargetFilePreview
{
    public required string Label { get; init; }
    public required string RelativePath { get; init; }
    public required string ActionText { get; init; }
    public required bool WillBackup { get; init; }
    public required bool WillSkip { get; init; }
}
