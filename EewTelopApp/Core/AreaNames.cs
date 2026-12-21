using System.Text.RegularExpressions;

namespace EewTelopApp.Core;

/// <summary>警報地域名の正規化と、テロップに出す表示用の名前づくり。</summary>
public static class AreaNames
{
    private static readonly Regex HokkaidoEast = new(@"^(根室|釧路|十勝|網走|北見|紋別)");
    private static readonly Regex HokkaidoCentral = new(@"^(石狩|空知|後志|胆振|日高)");
    private static readonly Regex HokkaidoSouth = new(@"^(渡島|檜山|奥尻)");
    private static readonly Regex HokkaidoNorth = new(@"^(上川|留萌|宗谷|利尻|礼文)");
    private static readonly Regex Prefecture = new(@"^(東京都|大阪府|京都府|.{2,3}県)");

    /// <summary>北海道の地方を、細分区域が全部そろったときに1つにまとめる定義（表示順は固定）。</summary>
    private static readonly (string Region, string[] Parts)[] HokkaidoRegions =
    {
        ("根室地方", new[] { "根室地方北部", "根室地方中部", "根室地方南部" }),
        ("釧路地方", new[] { "釧路地方北部", "釧路地方中南部" }),
        ("十勝地方", new[] { "十勝地方北部", "十勝地方中部", "十勝地方南部" }),
        ("日高地方", new[] { "日高地方西部", "日高地方中部", "日高地方東部" }),
        ("胆振地方", new[] { "胆振地方西部", "胆振地方中東部" }),
        ("石狩地方", new[] { "石狩地方北部", "石狩地方中部", "石狩地方南部" }),
        ("空知地方", new[] { "空知地方北部", "空知地方中部", "空知地方南部" }),
        ("後志地方", new[] { "後志地方北部", "後志地方東部", "後志地方西部" }),
        ("上川地方", new[] { "上川地方北部", "上川地方中部", "上川地方南部" }),
        ("留萌地方", new[] { "留萌地方中北部", "留萌地方南部" }),
        ("宗谷地方", new[] { "宗谷地方北部", "宗谷地方南部" }),
        ("渡島地方", new[] { "渡島地方北部", "渡島地方東部", "渡島地方西部" }),
    };

    /// <summary>地図ポリゴンと突き合わせるためのキー（例: 千葉県北西部 → 千葉）。</summary>
    public static string Normalize(string areaName)
    {
        if (string.IsNullOrWhiteSpace(areaName)) return "";

        switch (areaName)
        {
            case "北海道道東": return "北海道東部";
            case "北海道道央": return "北海道中部";
            case "北海道道南": return "北海道南部";
            case "北海道道北": return "北海道北部";
        }

        if (HokkaidoEast.IsMatch(areaName)) return "北海道東部";
        if (HokkaidoCentral.IsMatch(areaName)) return "北海道中部";
        if (HokkaidoSouth.IsMatch(areaName)) return "北海道南部";
        if (HokkaidoNorth.IsMatch(areaName)) return "北海道北部";

        var match = Prefecture.Match(areaName);
        if (match.Success)
        {
            string full = match.Value;
            return full.Substring(0, full.Length - 1);
        }
        return areaName;
    }

    /// <summary>
    /// テロップに並べる地域名。5件以上なら都道府県単位に畳み、
    /// 4件以下なら細分区域名のまま（北海道は全部そろった地方を1つにまとめる）。
    /// 受信順を保つので、表示順は毎回同じになる。
    /// </summary>
    public static IReadOnlyList<string> BuildDisplayAreas(IReadOnlyList<string> rawAreas, IReadOnlyList<string> areaKeys)
    {
        if (rawAreas.Count >= 5) return areaKeys;

        var rawSet = new HashSet<string>(rawAreas);
        var partToRegion = new Dictionary<string, string>();
        foreach (var (region, parts) in HokkaidoRegions)
        {
            if (parts.All(rawSet.Contains))
            {
                foreach (var p in parts) partToRegion[p] = region;
            }
        }

        var result = new List<string>();
        foreach (var raw in rawAreas)
        {
            string name = partToRegion.TryGetValue(raw, out var region) ? region : raw;
            if (!result.Contains(name)) result.Add(name);
        }
        return result;
    }
}
