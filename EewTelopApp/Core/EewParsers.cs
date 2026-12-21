using System.Globalization;
using System.Text.Json;

namespace EewTelopApp.Core;

/// <summary>Wolfx と P2P地震情報(code 556)の JSON を <see cref="EewReport"/> に変換する。</summary>
public static class EewParsers
{
    private static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    private static readonly string[] TimeFormats =
    {
        "yyyy/MM/dd HH:mm:ss",
        "yyyy/MM/dd HH:mm:ss.fff",
        "yyyy/MM/dd HH:mm:ss.FFFFFFF",
    };

    /// <summary>
    /// Wolfx jma_eew。警報(isWarn)かキャンセル報だけを返し、予報・心拍などは null。
    /// </summary>
    public static EewReport? ParseWolfx(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string eventId = Str(root, "EventID");
            if (eventId.Length == 0) return null;

            bool isCancel = Bool(root, "isCancel");
            bool isWarn = Bool(root, "isWarn");
            if (!isCancel && !isWarn) return null;

            var kind = Bool(root, "isTraining") ? EewKind.Training : EewKind.Real;
            int serial = Int(root, "Serial");
            DateTimeOffset? issued = ParseJst(Str(root, "AnnouncedTime"));

            if (isCancel)
            {
                return new EewReport(eventId, serial, "Wolfx", "", 0, 0, Array.Empty<string>(), kind, true, issued);
            }

            string hypo = Str(root, "Hypocenter");
            if (hypo.Length == 0) hypo = "不明";

            var areas = new List<string>();
            if (root.TryGetProperty("WarnArea", out var warnArea) && warnArea.ValueKind == JsonValueKind.Array)
            {
                foreach (var area in warnArea.EnumerateArray())
                {
                    string name;
                    if (area.ValueKind == JsonValueKind.String)
                    {
                        name = area.GetString() ?? "";
                    }
                    else if (area.ValueKind == JsonValueKind.Object)
                    {
                        // 警報の画面に「予報」止まりの地域を混ぜない
                        string type = Str(area, "Type");
                        if (type is "予報" or "Forecast") continue;
                        name = Str(area, "Chiiki");
                    }
                    else continue;

                    if (name.Length > 0 && !areas.Contains(name)) areas.Add(name);
                }
            }

            return new EewReport(eventId, serial, "Wolfx", hypo,
                Dbl(root, "Latitude"), Dbl(root, "Longitude"), areas, kind, false, issued);
        }
        catch (Exception ex)
        {
            AppLog.Write("Wolfx JSON の解析に失敗: " + Truncate(json), ex);
            return null;
        }
    }

    /// <summary>
    /// P2P地震情報 code 556（緊急地震速報・警報）。
    /// 同一地震の判定には P2P の id ではなく issue.eventId（気象庁の地震ID）を使い、Wolfx と揃える。
    /// </summary>
    public static EewReport? ParseP2P(string json, bool asReplay = false)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.Number) return null;
            if (code.GetInt32() != 556) return null;

            string p2pId = Str(root, "id");
            string eventId = "";
            int serial = 0;
            DateTimeOffset? issued = ParseJst(Str(root, "time"));

            if (root.TryGetProperty("issue", out var issue) && issue.ValueKind == JsonValueKind.Object)
            {
                eventId = Str(issue, "eventId");
                serial = Int(issue, "serial");
                issued = ParseJst(Str(issue, "time")) ?? issued;
            }
            // eventId が無い電文は P2P 固有IDで代用（Wolfx とは重複判定できない）
            if (eventId.Length == 0 && p2pId.Length > 0) eventId = "p2p:" + p2pId;
            if (eventId.Length == 0) return null;

            var kind = asReplay ? EewKind.Replay : Bool(root, "test") ? EewKind.Test : EewKind.Real;

            if (Bool(root, "cancelled"))
            {
                return new EewReport(eventId, serial, "P2P", "", 0, 0, Array.Empty<string>(), kind, true, issued);
            }

            string hypo = "不明";
            double lat = 0, lon = 0;
            if (root.TryGetProperty("earthquake", out var eq) && eq.ValueKind == JsonValueKind.Object &&
                eq.TryGetProperty("hypocenter", out var hc) && hc.ValueKind == JsonValueKind.Object)
            {
                string n = Str(hc, "name");
                if (n.Length > 0) hypo = n;
                lat = Dbl(hc, "latitude");
                lon = Dbl(hc, "longitude");
            }

            var areas = new List<string>();
            if (root.TryGetProperty("areas", out var areasEl) && areasEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in areasEl.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    string name = Str(a, "name");
                    if (name.Length > 0 && !areas.Contains(name)) areas.Add(name);
                }
            }

            return new EewReport(eventId, serial, "P2P", hypo, lat, lon, areas, kind, false, issued);
        }
        catch (Exception ex)
        {
            AppLog.Write("P2P JSON の解析に失敗: " + Truncate(json), ex);
            return null;
        }
    }

    /// <summary>発表時刻が now から maxAge 以上古いか。時刻が読めなければ false（=捨てない）。</summary>
    public static bool IsStale(EewReport report, DateTimeOffset now, TimeSpan maxAge)
        => report.IssuedAt is { } t && now - t > maxAge;

    public static DateTimeOffset? ParseJst(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (DateTime.TryParseExact(s, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return new DateTimeOffset(dt, Jst);
        return null;
    }

    private static string Str(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => "",
        };
    }

    private static bool Bool(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    // 報数は数値で来る配信も文字列("2")で来る配信もあるので両方読む
    private static int Int(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int j)) return j;
        return 0;
    }

    private static double Dbl(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) ? d : 0;

    private static string Truncate(string s) => s.Length <= 200 ? s : s.Substring(0, 200) + "…";
}
