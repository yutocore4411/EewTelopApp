namespace EewTelopApp.Core;

public enum ApplyResult
{
    /// <summary>重複・古い報・優先度が低い報などで、何も変えなかった</summary>
    Ignored,
    /// <summary>新しい地震の最初の報（音とテロップを開始）</summary>
    Started,
    /// <summary>同じ地震の続報（地域などを更新）</summary>
    Updated,
    /// <summary>この地震の取り消し</summary>
    Cancelled,
}

/// <summary>
/// いま画面に出している警報の状態。画面には依存しないので単体テストできる。
/// 同じ地震は EventID で束ねるので、Wolfx と P2P の両方から来ても1件として扱う。
/// </summary>
public sealed class AlertModel
{
    private static readonly TimeSpan EndedMemory = TimeSpan.FromMinutes(10);

    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, DateTimeOffset> _ended = new();
    private readonly List<string> _rawAreas = new();
    private readonly List<string> _areaKeys = new();

    public AlertModel(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public bool Active { get; private set; }
    public bool Cancelled { get; private set; }
    public string EventId { get; private set; } = "";
    public int Serial { get; private set; }
    public EewKind Kind { get; private set; } = EewKind.Real;
    public string Hypocenter { get; private set; } = "";
    public double Latitude { get; private set; } = 35.6;
    public double Longitude { get; private set; } = 140.1;
    public IReadOnlyList<string> RawAreas => _rawAreas;
    public IReadOnlyList<string> AreaKeys => _areaKeys;

    public ApplyResult Apply(EewReport r)
    {
        var now = _clock();
        Purge(now);
        if (string.IsNullOrEmpty(r.EventId)) return ApplyResult.Ignored;

        bool sameEvent = Active && r.EventId == EventId;

        if (r.IsCancel)
        {
            // 別の地震のキャンセルで、いま出ている警報を消さない
            if (!sameEvent || Cancelled) return ApplyResult.Ignored;
            Cancelled = true;
            return ApplyResult.Cancelled;
        }

        if (sameEvent)
        {
            // 取り消し後や、古い報（Wolfx/P2Pで到着順が前後した場合）は無視
            if (Cancelled || r.Serial < Serial) return ApplyResult.Ignored;
            Merge(r, newer: r.Serial > Serial);
            return ApplyResult.Updated;
        }

        // 終わった/消した地震の遅れて届いた重複で、警報を復活させない（リプレイは除く）
        if (r.Kind != EewKind.Replay && _ended.ContainsKey(r.EventId)) return ApplyResult.Ignored;

        // 本物の警報の最中に、訓練・テスト・リプレイで上書きしない
        if (Active && !Cancelled && Kind == EewKind.Real && r.Kind != EewKind.Real) return ApplyResult.Ignored;

        if (Active) _ended[EventId] = now;
        BeginNew(r);
        return ApplyResult.Started;
    }

    /// <summary>画面を平常に戻す。この地震の遅れた重複報は以後無視する。</summary>
    public void Dismiss()
    {
        if (Active && EventId.Length > 0) _ended[EventId] = _clock();
        Active = false;
        Cancelled = false;
        EventId = "";
        Serial = 0;
        Hypocenter = "";
        _rawAreas.Clear();
        _areaKeys.Clear();
    }

    private void BeginNew(EewReport r)
    {
        _rawAreas.Clear();
        _areaKeys.Clear();
        Active = true;
        Cancelled = false;
        EventId = r.EventId;
        Serial = r.Serial;
        Kind = r.Kind;
        Hypocenter = r.Hypocenter;
        if (r.Latitude > 0 && r.Longitude > 0)
        {
            Latitude = r.Latitude;
            Longitude = r.Longitude;
        }
        AddAreas(r.Areas);
    }

    private void Merge(EewReport r, bool newer)
    {
        if (newer)
        {
            Serial = r.Serial;
            if (r.Hypocenter.Length > 0) Hypocenter = r.Hypocenter;
            if (r.Latitude > 0 && r.Longitude > 0)
            {
                Latitude = r.Latitude;
                Longitude = r.Longitude;
            }
        }
        AddAreas(r.Areas);
    }

    private void AddAreas(IReadOnlyList<string> areas)
    {
        foreach (string raw in areas)
        {
            if (!_rawAreas.Contains(raw)) _rawAreas.Add(raw);
            string key = AreaNames.Normalize(raw);
            if (key.Length > 0 && !_areaKeys.Contains(key)) _areaKeys.Add(key);
        }
    }

    private void Purge(DateTimeOffset now)
    {
        if (_ended.Count == 0) return;
        foreach (var id in _ended.Where(kv => now - kv.Value > EndedMemory).Select(kv => kv.Key).ToList())
            _ended.Remove(id);
    }
}
