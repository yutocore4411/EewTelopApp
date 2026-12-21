namespace EewTelopApp.Core;

/// <summary>この報の種別。Real 以外は本物の警報より優先度が低い。</summary>
public enum EewKind
{
    /// <summary>本物の緊急地震速報（警報）</summary>
    Real,
    /// <summary>気象庁の訓練報（Wolfx: isTraining）</summary>
    Training,
    /// <summary>配信試験・Tキーのテスト</summary>
    Test,
    /// <summary>Pキーによる過去電文のリプレイ</summary>
    Replay,
}

/// <summary>Wolfx / P2P地震情報のどちらから来ても同じ形に揃えた1報。</summary>
public sealed record EewReport(
    string EventId,
    int Serial,
    string Source,
    string Hypocenter,
    double Latitude,
    double Longitude,
    IReadOnlyList<string> Areas,
    EewKind Kind,
    bool IsCancel,
    DateTimeOffset? IssuedAt);
