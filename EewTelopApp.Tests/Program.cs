using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using EewTelopApp.Core;

internal static class Program
{
    private static int _failures;
    private static int _checks;

    private static void Check(bool condition, string name)
    {
        _checks++;
        if (condition) { Console.WriteLine($"  ok   {name}"); return; }
        _failures++;
        Console.WriteLine($"  FAIL {name}");
    }

    private static async Task<int> Main()
    {
        Console.WriteLine("[AreaNames]");
        TestAreaNames();
        Console.WriteLine("[Parsers]");
        TestParsers();
        Console.WriteLine("[AlertModel]");
        TestAlertModel();
        Console.WriteLine("[FeedClient]");
        await TestFeedClientAsync();

        Console.WriteLine();
        Console.WriteLine(_failures == 0 ? $"全 {_checks} 件 OK" : $"{_failures} / {_checks} 件 失敗");
        return _failures == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------
    private static void TestAreaNames()
    {
        Check(AreaNames.Normalize("千葉県北西部") == "千葉", "千葉県北西部 → 千葉");
        Check(AreaNames.Normalize("東京都２３区") == "東京", "東京都２３区 → 東京");
        Check(AreaNames.Normalize("神奈川県東部") == "神奈川", "神奈川県東部 → 神奈川");
        Check(AreaNames.Normalize("大阪府北部") == "大阪", "大阪府北部 → 大阪");
        Check(AreaNames.Normalize("十勝地方中部") == "北海道東部", "十勝地方中部 → 北海道東部");
        Check(AreaNames.Normalize("北海道道東") == "北海道東部", "北海道道東 → 北海道東部");
        Check(AreaNames.Normalize("") == "", "空文字は空");

        var parts = new[] { "根室地方北部", "根室地方中部", "根室地方南部", "釧路地方北部" };
        var keys = parts.Select(AreaNames.Normalize).Distinct().ToList();
        var disp = AreaNames.BuildDisplayAreas(parts, keys);
        Check(disp.SequenceEqual(new[] { "根室地方", "釧路地方北部" }), "北海道の細分区域が全部そろった地方だけ1つにまとまる");

        var five = new[] { "千葉県北西部", "東京都２３区", "神奈川県東部", "埼玉県南部", "茨城県南部" };
        var fiveKeys = five.Select(AreaNames.Normalize).ToList();
        Check(AreaNames.BuildDisplayAreas(five, fiveKeys).SequenceEqual(fiveKeys), "5件以上は都道府県単位に畳む");
        Check(AreaNames.BuildDisplayAreas(parts, keys).SequenceEqual(AreaNames.BuildDisplayAreas(parts, keys)), "表示順は毎回同じ");
    }

    // ---------------------------------------------------------------
    private const string WolfxWarn = """
    {"type":"jma_eew","Title":"緊急地震速報（警報）","EventID":"20261218215500","Serial":2,
     "AnnouncedTime":"2026/12/18 21:55:30","Hypocenter":"北海道東方沖","Latitude":43.1,"Longitude":146.0,
     "WarnArea":[{"Chiiki":"根室地方北部","Type":"警報"},{"Chiiki":"釧路地方北部","Type":"予報"},{"Chiiki":"十勝地方南部","Type":"警報"}],
     "isTraining":false,"isWarn":true,"isFinal":false,"isCancel":false}
    """;

    private static void TestParsers()
    {
        var w = EewParsers.ParseWolfx(WolfxWarn);
        Check(w != null && w.EventId == "20261218215500" && w.Serial == 2 && w.Kind == EewKind.Real, "Wolfx 警報を読める");
        Check(w != null && w.Areas.SequenceEqual(new[] { "根室地方北部", "十勝地方南部" }), "Wolfx は「予報」止まりの地域を警報に混ぜない");
        Check(w != null && w.IssuedAt == new DateTimeOffset(2026, 12, 18, 21, 55, 30, TimeSpan.FromHours(9)), "発表時刻をJSTとして読む");

        Check(EewParsers.ParseWolfx("""{"EventID":"1","Serial":1,"isWarn":false,"isCancel":false}""") == null, "予報(isWarn=false)は無視");
        Check(EewParsers.ParseWolfx("""{"type":"heartbeat","timestamp":1}""") == null, "心拍メッセージは無視");
        Check(EewParsers.ParseWolfx("{壊れたJSON") == null, "壊れたJSONでも落ちない");

        var c = EewParsers.ParseWolfx("""{"EventID":"X1","Serial":3,"isWarn":false,"isCancel":true,"WarnArea":[]}""");
        Check(c != null && c.IsCancel && c.EventId == "X1", "Wolfx キャンセル報");

        var t = EewParsers.ParseWolfx("""{"EventID":"X2","isWarn":true,"isTraining":true,"WarnArea":["千葉県北西部"]}""");
        Check(t != null && t.Kind == EewKind.Training && t.Areas.Count == 1, "訓練報は Training、文字列だけの地域も読める");

        const string p2p = """
        {"_id":"a","code":556,"id":"p2p-aaa","time":"2026/12/18 21:55:31.123",
         "issue":{"time":"2026/12/18 21:55:30","eventId":"20261218215500","serial":"2"},
         "earthquake":{"hypocenter":{"name":"北海道東方沖","latitude":43.1,"longitude":146.0},"magnitude":6.8},
         "test":false,"cancelled":false,
         "areas":[{"pref":"北海道","name":"根室地方北部","scaleFrom":50},{"pref":"北海道","name":"十勝地方南部"}]}
        """;
        var p = EewParsers.ParseP2P(p2p);
        Check(p != null && p.EventId == "20261218215500", "P2P は issue.eventId をIDに使う（Wolfxと同じ）");
        Check(p != null && p.Serial == 2, "P2P の serial（文字列 \"2\"）");
        var p2pStrSerial = EewParsers.ParseP2P(p2p.Replace("\"serial\":\"2\"", "\"serial\":2"));
        Check(p2pStrSerial != null && p2pStrSerial.Serial == 2, "P2P の serial（数値）");
        Check(p != null && p.Areas.Count == 2 && p.Hypocenter == "北海道東方沖" && p.Latitude == 43.1, "P2P の震源・地域");

        Check(EewParsers.ParseP2P(p2p.Replace("\"test\":false", "\"test\":true"))?.Kind == EewKind.Test, "P2P の配信試験は Test");
        Check(EewParsers.ParseP2P(p2p, asReplay: true)?.Kind == EewKind.Replay, "リプレイ指定は Replay");
        Check(EewParsers.ParseP2P("""{"code":551,"id":"x"}""") == null, "code 556 以外は無視");
        Check(EewParsers.ParseP2P(p2p.Replace("\"cancelled\":false", "\"cancelled\":true"))?.IsCancel == true, "P2P キャンセル");
        var noIssue = EewParsers.ParseP2P("""{"code":556,"id":"only-id","areas":[]}""");
        Check(noIssue != null && noIssue.EventId == "p2p:only-id", "eventId が無ければ P2P の id で代用");

        var now = new DateTimeOffset(2026, 12, 18, 12, 56, 0, TimeSpan.Zero); // = JST 21:56:00
        Check(!EewParsers.IsStale(w!, now, TimeSpan.FromMinutes(2)), "30秒前の報は古くない");
        Check(EewParsers.IsStale(w!, now.AddMinutes(10), TimeSpan.FromMinutes(2)), "10分前の報は古い");
        Check(!EewParsers.IsStale(EewParsers.ParseWolfx("""{"EventID":"Z","isWarn":true}""")!, now, TimeSpan.FromMinutes(2)), "時刻が読めない報は捨てない");
    }

    // ---------------------------------------------------------------
    private static EewReport R(string id, int serial, string source, string[] areas, EewKind kind = EewKind.Real,
        bool cancel = false, string hypo = "震源A", double lat = 35, double lon = 139)
        => new(id, serial, source, hypo, lat, lon, areas, kind, cancel, null);

    private static void TestAlertModel()
    {
        var t = new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);
        var m = new AlertModel(() => t);

        Check(m.Apply(R("E1", 1, "Wolfx", new[] { "千葉県北西部" })) == ApplyResult.Started, "最初の報は Started");
        Check(m.Apply(R("E1", 1, "P2P", new[] { "千葉県北西部" })) == ApplyResult.Updated, "同じ地震がP2Pからも来ても Started にならない（音が鳴り直さない）");
        Check(m.Apply(R("E1", 2, "P2P", new[] { "東京都２３区" })) == ApplyResult.Updated && m.Serial == 2, "続報で地域が増える");
        Check(m.RawAreas.Count == 2 && m.AreaKeys.SequenceEqual(new[] { "千葉", "東京" }), "地域は積み上がり、重複しない");
        Check(m.Apply(R("E1", 1, "Wolfx", new[] { "埼玉県南部" })) == ApplyResult.Ignored && m.RawAreas.Count == 2, "到着順が前後した古い報は無視（地域も増えない）");

        Check(m.Apply(R("OTHER", 1, "P2P", Array.Empty<string>(), cancel: true)) == ApplyResult.Ignored && m.Active && !m.Cancelled, "別の地震のキャンセルで警報が消えない");
        Check(m.Apply(R("E1", 3, "Wolfx", Array.Empty<string>(), cancel: true)) == ApplyResult.Cancelled && m.Cancelled, "この地震のキャンセルは反映");
        Check(m.Apply(R("E1", 3, "P2P", new[] { "千葉県北西部" })) == ApplyResult.Ignored && m.Cancelled, "取り消し後に遅れて届いた報で復活しない");

        m.Dismiss();
        Check(!m.Active, "Dismiss で平常に戻る");
        Check(m.Apply(R("E1", 4, "P2P", new[] { "千葉県北西部" })) == ApplyResult.Ignored && !m.Active, "消したあとに遅れて届いた同じ地震の報で復活しない");
        t = t.AddMinutes(11);
        Check(m.Apply(R("E1", 5, "P2P", new[] { "千葉県北西部" })) == ApplyResult.Started, "10分たてば同じIDでも受け付ける");
        m.Dismiss();

        // 優先度
        var m2 = new AlertModel(() => t);
        m2.Apply(R("REAL", 1, "Wolfx", new[] { "千葉県北西部" }));
        Check(m2.Apply(R("TEST", 1, "P2P", new[] { "愛知県西部" }, EewKind.Test)) == ApplyResult.Ignored && m2.EventId == "REAL", "本物の警報中に配信試験が来ても上書きしない");
        Check(m2.Apply(R("TRAIN", 1, "Wolfx", new[] { "愛知県西部" }, EewKind.Training)) == ApplyResult.Ignored && m2.EventId == "REAL", "本物の警報中に訓練報が来ても上書きしない");
        Check(m2.Apply(R("REAL2", 1, "Wolfx", new[] { "大阪府北部" })) == ApplyResult.Started && m2.EventId == "REAL2", "別の本物の地震は新しい方に切り替わる");
        Check(m2.Apply(R("REAL", 9, "P2P", new[] { "千葉県北西部" })) == ApplyResult.Ignored && m2.EventId == "REAL2", "切り替え前の地震の遅れた報で戻らない");

        var m3 = new AlertModel(() => t);
        m3.Apply(R("TEST", 1, "P2P", new[] { "愛知県西部" }, EewKind.Test));
        Check(m3.Apply(R("REAL", 1, "Wolfx", new[] { "千葉県北西部" })) == ApplyResult.Started && m3.Kind == EewKind.Real, "テスト表示中でも本物が来たら本物に切り替わる");

        // リプレイは終わった地震でも再生できる
        var m4 = new AlertModel(() => t);
        m4.Apply(R("E9", 1, "P2P", new[] { "千葉県北西部" }));
        m4.Dismiss();
        Check(m4.Apply(R("E9", 1, "P2P", new[] { "千葉県北西部" }, EewKind.Replay)) == ApplyResult.Started, "リプレイは消した地震でも再生できる");

        // 震源座標: 0 のときは直前の座標を保つ
        var m5 = new AlertModel(() => t);
        m5.Apply(R("E5", 1, "Wolfx", new[] { "千葉県北西部" }, lat: 40, lon: 140));
        m5.Apply(R("E5", 2, "P2P", new[] { "東京都２３区" }, lat: 0, lon: 0));
        Check(m5.Latitude == 40 && m5.Longitude == 140, "続報の座標が空でも震源が消えない");
    }

    // ---------------------------------------------------------------
    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task TestFeedClientAsync()
    {
        int port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();

        // 日本語（3バイト文字）を含む大きなJSON。フレームの境目で文字の途中を切る。
        string big = "{\"EventID\":\"BIG\",\"pad\":\"" + string.Concat(Enumerable.Repeat("あいう", 12000)) + "\"}";
        byte[] bigBytes = Encoding.UTF8.GetBytes(big);
        int cut1 = 20001; // 3バイト文字の途中
        int cut2 = 70000;

        var serverTask = Task.Run(async () =>
        {
            // 1回目の接続: 3分割で大きな電文 → 続けて小さな電文 → サーバー側から正常切断
            var ctx1 = await listener.GetContextAsync();
            var ws1 = (await ctx1.AcceptWebSocketAsync(null)).WebSocket;
            await ws1.SendAsync(bigBytes.AsMemory(0, cut1), WebSocketMessageType.Text, false, CancellationToken.None);
            await ws1.SendAsync(bigBytes.AsMemory(cut1, cut2 - cut1), WebSocketMessageType.Text, false, CancellationToken.None);
            await ws1.SendAsync(bigBytes.AsMemory(cut2), WebSocketMessageType.Text, true, CancellationToken.None);
            await ws1.SendAsync(Encoding.UTF8.GetBytes("{\"small\":1}"), WebSocketMessageType.Text, true, CancellationToken.None);
            await ws1.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);

            // 2回目の接続（クライアントの自動再接続）
            var ctx2 = await listener.GetContextAsync();
            var ws2 = (await ctx2.AcceptWebSocketAsync(null)).WebSocket;
            await ws2.SendAsync(Encoding.UTF8.GetBytes("{\"after\":\"reconnect\"}"), WebSocketMessageType.Text, true, CancellationToken.None);
            await Task.Delay(1500);
            try { await ws2.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
        });

        var received = new List<(string Text, bool Initial)>();
        var states = new List<FeedState>();
        var gotAfter = new TaskCompletionSource();
        var client = new FeedClient("test", new Uri($"ws://localhost:{port}/"),
            (text, initial) =>
            {
                lock (received) received.Add((text, initial));
                if (text.Contains("reconnect")) gotAfter.TrySetResult();
            },
            c => { lock (states) states.Add(c.State); },
            backoff: _ => TimeSpan.FromMilliseconds(100));

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        var winner = await Task.WhenAny(gotAfter.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Check(winner == gotAfter.Task, "切断後に自動再接続して、次のメッセージを受け取れる");

        lock (received)
        {
            Check(received.Count >= 3, "メッセージ数（大・小・再接続後）");
            Check(received.Count > 0 && received[0].Text == big, "3フレームに分割され、文字の途中で切れた約11万バイトの電文を欠けずに復元できる");
            Check(received.Count > 1 && received[1].Text == "{\"small\":1}", "続く小さな電文も正しく受け取れる");
            Check(received.Count > 0 && received[0].Initial, "接続直後のメッセージは initial=true");
        }
        lock (states)
        {
            Check(states.Contains(FeedState.Connected) && states.Contains(FeedState.Disconnected), "状態が 接続→切断 と遷移する");
        }

        cts.Cancel();
        var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5)));
        Check(finished == run, "キャンセルで RunAsync が終了する");

        // つながらない相手でもビジーループにならず、状態とエラー理由が分かる。
        // 接続拒否が返るまでの時間は環境で違うので、時間ではなく「3回試すまで」待って測る。
        int deadPort = FreePort();
        int attempts = 0;
        var dead = new FeedClient("dead", new Uri($"ws://localhost:{deadPort}/"), (_, _) => { },
            c => { if (c.State == FeedState.Connecting) Interlocked.Increment(ref attempts); },
            backoff: _ => TimeSpan.FromMilliseconds(300));
        using var cts2 = new CancellationTokenSource();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var run2 = dead.RunAsync(cts2.Token);
        while (Volatile.Read(ref attempts) < 3 && watch.Elapsed < TimeSpan.FromSeconds(30))
            await Task.Delay(50);
        watch.Stop();
        int tried = Volatile.Read(ref attempts);
        Check(tried >= 3, $"つながらなくても再接続を繰り返す（{tried}回, {watch.Elapsed.TotalSeconds:F1}秒）");
        Check(dead.State is FeedState.Disconnected or FeedState.Connecting && dead.LastError != null, "つながらないときは状態とエラー理由が分かる");
        // 1回目は待たずに接続するので、間隔は (試行回数-1) 回分。各300msなら平均0.25秒以上あるはず。ビジーループなら大きく下回る
        Check(tried >= 2 && watch.Elapsed.TotalSeconds / (tried - 1) >= 0.25, "再接続の間隔をあけている（ビジーループではない）");
        cts2.Cancel();
        await Task.WhenAny(run2, Task.Delay(3000));

        listener.Stop();
        try { await serverTask; } catch { }
    }
}
