using System.Drawing;
using System.Drawing.Drawing2D;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using EewTelopApp.Core;

namespace EewTelopApp
{
    public partial class Form1 : Form
    {
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern int mciSendString(string command, StringBuilder? returnString, int returnLength, IntPtr hwndCallback);

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

        /// <summary>接続直後に届いた報がこれより古ければ「前回分の再送」とみなして捨てる</summary>
        private static readonly TimeSpan MaxSnapshotAge = TimeSpan.FromMinutes(2);

        private static readonly Color PanelBack = Color.FromArgb(10, 32, 68);

        private readonly AlertModel _model = new();
        private readonly Dictionary<string, List<PointF[]>> _geoPolygons = new();
        private string? _geoError;

        private readonly FeedClient _wolfx;
        private readonly FeedClient _p2p;
        private readonly CancellationTokenSource _cts = new();

        private bool _isPreRed;
        private int _replayToken;

        private string _mp3Path = "";
        private SoundPlayer? _wavPlayer;

        private readonly System.Windows.Forms.Timer _autoResetTimer = new() { Interval = 180000 };
        private readonly System.Windows.Forms.Timer _preRedTimer = new() { Interval = 1500 };
        private readonly System.Windows.Forms.Timer _cancelTimer = new() { Interval = 8000 };

        public Form1()
        {
            InitializeComponent();
            this.DoubleBuffered = true;
            this.ClientSize = new Size(1280, 360);
            this.Text = "緊急地震速報（警報）モニター [T: テスト / P: 直近の警報をリプレイ / R: リセット]";
            this.BackColor = Color.FromArgb(10, 35, 70);

            LoadJapanGeoJson("eew_area.geojson");

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            _mp3Path = Path.Combine(baseDir, "eew_alert.mp3");
            string wavPath = Path.Combine(baseDir, "eew_alert.wav");
            if (File.Exists(wavPath))
            {
                try
                {
                    _wavPlayer = new SoundPlayer(wavPath);
                    _wavPlayer.Load();
                }
                catch (Exception ex)
                {
                    AppLog.Write("wav の読み込みに失敗", ex);
                    _wavPlayer = null;
                }
            }

            _autoResetTimer.Tick += (s, e) => ResetAlertState();
            _preRedTimer.Tick += (s, e) =>
            {
                _preRedTimer.Stop();
                _isPreRed = false;
                Invalidate();
            };
            _cancelTimer.Tick += (s, e) => ResetAlertState();

            _wolfx = new FeedClient("Wolfx", new Uri("wss://ws-api.wolfx.jp/jma_eew"),
                (json, initial) => OnFeedReport(EewParsers.ParseWolfx(json), initial), OnFeedStatusChanged);
            _p2p = new FeedClient("P2P", new Uri("wss://api.p2pquake.net/v2/ws"),
                (json, initial) => OnFeedReport(EewParsers.ParseP2P(json), initial), OnFeedStatusChanged);

            this.KeyPreview = true;
            this.KeyDown += async (s, e) =>
            {
                try
                {
                    if (e.KeyCode == Keys.T) await RunTestSimulationAsync();
                    else if (e.KeyCode == Keys.P) await ReplayLatestAlertAsync();
                    else if (e.KeyCode == Keys.R) ResetAlertState();
                }
                catch (Exception ex)
                {
                    AppLog.Write("キー操作の処理で例外", ex);
                }
            };

            this.Load += (s, e) =>
            {
                _ = _wolfx.RunAsync(_cts.Token);
                _ = _p2p.RunAsync(_cts.Token);
            };

            this.FormClosing += (s, e) =>
            {
                _cts.Cancel();
                _autoResetTimer.Stop();
                _preRedTimer.Stop();
                _cancelTimer.Stop();
                StopSound();
            };
        }

        // ==========================================
        // 1. 受信 → 画面スレッドへ
        // ==========================================
        // 受信スレッドから呼ばれる
        private void OnFeedReport(EewReport? report, bool initial)
        {
            if (report == null) return;

            if (initial && EewParsers.IsStale(report, DateTimeOffset.UtcNow, MaxSnapshotAge))
            {
                AppLog.Write($"[{report.Source}] 接続直後の古い報を無視: {report.EventId} #{report.Serial}");
                return;
            }
            PostToUi(() => ApplyReport(report));
        }

        private void OnFeedStatusChanged(FeedClient _) => PostToUi(Invalidate);

        private void PostToUi(Action action)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(action); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        // 画面スレッドで実行
        private void ApplyReport(EewReport report)
        {
            if (IsDisposed) return;
            var result = _model.Apply(report);
            switch (result)
            {
                case ApplyResult.Started:
                    _isPreRed = true;
                    _preRedTimer.Stop();
                    _preRedTimer.Start();
                    _cancelTimer.Stop();
                    RestartAutoReset();
                    PlayAlertSound();
                    break;
                case ApplyResult.Updated:
                    RestartAutoReset();
                    break;
                case ApplyResult.Cancelled:
                    StopSound();
                    _isPreRed = false;
                    _preRedTimer.Stop();
                    _autoResetTimer.Stop();
                    _cancelTimer.Stop();
                    _cancelTimer.Start();
                    break;
                default:
                    return;
            }
            Invalidate();
        }

        private void RestartAutoReset()
        {
            _autoResetTimer.Stop();
            _autoResetTimer.Start();
        }

        private void ResetAlertState()
        {
            _replayToken++;
            _autoResetTimer.Stop();
            _preRedTimer.Stop();
            _cancelTimer.Stop();
            StopSound();
            _isPreRed = false;
            _model.Dismiss();
            Invalidate();
        }

        // ==========================================
        // 2. 音
        // ==========================================
        private void PlayAlertSound()
        {
            if (TryPlayMp3()) return;
            if (_wavPlayer != null)
            {
                try { _wavPlayer.Play(); return; }
                catch (Exception ex) { AppLog.Write("wav の再生に失敗", ex); }
            }
            // 音声ファイルが無くても無音にならないようにする
            try { SystemSounds.Exclamation.Play(); } catch { }
        }

        private bool TryPlayMp3()
        {
            if (!File.Exists(_mp3Path)) return false;
            try
            {
                mciSendString("close eew_sound", null, 0, IntPtr.Zero);
                if (mciSendString($"open \"{_mp3Path}\" type mpegvideo alias eew_sound", null, 0, IntPtr.Zero) != 0) return false;
                return mciSendString("play eew_sound from 0", null, 0, IntPtr.Zero) == 0;
            }
            catch (Exception ex)
            {
                AppLog.Write("mp3 の再生に失敗", ex);
                return false;
            }
        }

        private void StopSound()
        {
            try { mciSendString("close eew_sound", null, 0, IntPtr.Zero); } catch { }
            try { _wavPlayer?.Stop(); } catch { }
        }

        // ==========================================
        // 3. 気象庁 府県予報区GeoJSON（eew_area.geojson）読み込み
        // ==========================================
        private void LoadJapanGeoJson(string filePath)
        {
            string fullPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, filePath);
            if (!File.Exists(fullPath))
            {
                _geoError = $"地図データ（{filePath}）が見つかりません";
                AppLog.Write(_geoError);
                return;
            }

            try
            {
                string json = File.ReadAllText(fullPath, Encoding.UTF8);
                using JsonDocument doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("features", out JsonElement features))
                {
                    _geoError = $"{filePath} に features がありません";
                    return;
                }

                foreach (JsonElement feature in features.EnumerateArray())
                {
                    try
                    {
                        LoadFeature(feature);
                    }
                    catch (Exception ex)
                    {
                        // 1地域が壊れていても、残りの地図は出す
                        AppLog.Write("GeoJSON の1地物を読み飛ばしました", ex);
                    }
                }
                if (_geoPolygons.Count == 0) _geoError = $"{filePath} から地域を読み込めませんでした";
            }
            catch (Exception ex)
            {
                _geoError = $"{filePath} の読み込みに失敗しました";
                AppLog.Write(_geoError, ex);
            }
        }

        private void LoadFeature(JsonElement feature)
        {
            string rawName = "";
            if (feature.TryGetProperty("properties", out JsonElement props) && props.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in props.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) continue;
                    string val = prop.Value.GetString() ?? "";
                    if (Regex.IsMatch(val, @"[\u4E00-\u9FAF]"))
                    {
                        rawName = val;
                        break;
                    }
                }
            }

            string areaKey = AreaNames.Normalize(rawName);
            if (string.IsNullOrEmpty(areaKey)) return;
            if (!feature.TryGetProperty("geometry", out JsonElement geom) || geom.ValueKind != JsonValueKind.Object) return;
            if (!geom.TryGetProperty("type", out JsonElement typeEl) || !geom.TryGetProperty("coordinates", out JsonElement coords)) return;
            string geomType = typeEl.GetString() ?? "";

            if (!_geoPolygons.TryGetValue(areaKey, out var list))
            {
                list = new List<PointF[]>();
                _geoPolygons[areaKey] = list;
            }

            if (geomType == "Polygon")
            {
                AddPolygonRing(list, coords);
            }
            else if (geomType == "MultiPolygon")
            {
                foreach (JsonElement poly in coords.EnumerateArray()) AddPolygonRing(list, poly);
            }
        }

        private static void AddPolygonRing(List<PointF[]> list, JsonElement polygonCoords)
        {
            if (polygonCoords.GetArrayLength() == 0) return;
            JsonElement outerRing = polygonCoords[0];

            var pts = new List<PointF>();
            foreach (JsonElement coord in outerRing.EnumerateArray())
            {
                if (coord.GetArrayLength() >= 2)
                {
                    pts.Add(new PointF((float)coord[0].GetDouble(), (float)coord[1].GetDouble()));
                }
            }
            if (pts.Count >= 3) list.Add(pts.ToArray());
        }

        // ==========================================
        // 4. 画面描画
        // ==========================================
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            if (_model.Active && _isPreRed && !_model.Cancelled)
            {
                DrawPreRedTelop(g);
                return;
            }

            int mapWidth = 380;
            Rectangle mapRect = new Rectangle(0, 0, mapWidth, this.ClientSize.Height);
            Rectangle panelRect = new Rectangle(mapWidth, 0, this.ClientSize.Width - mapWidth, this.ClientSize.Height);
            DrawMapArea(g, mapRect);
            DrawTelopPanel(g, panelRect);
        }

        private static string KindLabel(EewKind kind) => kind switch
        {
            EewKind.Training => "【訓練】",
            EewKind.Test => "【テスト】",
            EewKind.Replay => "【リプレイ】",
            _ => "",
        };

        private static Color HeaderColor(EewKind kind)
            => kind == EewKind.Real ? Color.FromArgb(190, 20, 25) : Color.FromArgb(70, 95, 170);

        private void DrawPreRedTelop(Graphics g)
        {
            using (var bgBrush = new SolidBrush(PanelBack))
            {
                g.FillRectangle(bgBrush, this.ClientRectangle);
            }
            int boxW = 420;
            int boxH = 74;
            int x = (this.ClientSize.Width - boxW) / 2;
            int y = (this.ClientSize.Height - boxH) / 2;
            Rectangle rect = new Rectangle(x, y, boxW, boxH);
            bool real = _model.Kind == EewKind.Real;
            using (var boxBrush = new SolidBrush(real ? Color.FromArgb(215, 15, 20) : Color.FromArgb(80, 105, 185)))
            using (var whitePen = new Pen(Color.White, 3.5f))
            using (var font = new Font("Meiryo UI", 32, FontStyle.Bold))
            using (var tagFont = new Font("Meiryo UI", 16, FontStyle.Bold))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.FillRectangle(boxBrush, rect);
                g.DrawRectangle(whitePen, rect);
                g.DrawString("緊急地震速報", font, Brushes.White, rect, sf);
                if (!real)
                {
                    var tagRect = new Rectangle(x, y + boxH + 6, boxW, 34);
                    g.DrawString(KindLabel(_model.Kind) + "本物の警報ではありません", tagFont, Brushes.White, tagRect, sf);
                }
            }
        }

        private void DrawMapArea(Graphics g, Rectangle rect)
        {
            using (var seaBrush = new SolidBrush(Color.FromArgb(12, 48, 95)))
            {
                g.FillRectangle(seaBrush, rect);
            }

            if (_geoPolygons.Count == 0)
            {
                using (var font = new Font("Meiryo UI", 11, FontStyle.Bold))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    var inner = new Rectangle(rect.X + 20, rect.Y, rect.Width - 40, rect.Height);
                    g.DrawString(_geoError ?? "地図データがありません", font, Brushes.Orange, inner, sf);
                }
                return;
            }

            bool showWarn = _model.Active && !_model.Cancelled;
            var warned = new HashSet<string>(_model.AreaKeys);

            float minLon = 128.0f, maxLon = 146.5f;
            float minLat = 30.0f, maxLat = 45.8f;
            if (showWarn && warned.Count > 0)
            {
                float tMinLon = (float)_model.Longitude, tMaxLon = (float)_model.Longitude;
                float tMinLat = (float)_model.Latitude, tMaxLat = (float)_model.Latitude;
                foreach (string areaKey in warned)
                {
                    if (!_geoPolygons.TryGetValue(areaKey, out var polyList)) continue;
                    foreach (PointF[] poly in polyList)
                    {
                        foreach (PointF pt in poly)
                        {
                            if (Math.Abs(pt.X - _model.Longitude) < 6.0 && Math.Abs(pt.Y - _model.Latitude) < 6.0)
                            {
                                if (pt.X < tMinLon) tMinLon = pt.X;
                                if (pt.X > tMaxLon) tMaxLon = pt.X;
                                if (pt.Y < tMinLat) tMinLat = pt.Y;
                                if (pt.Y > tMaxLat) tMaxLat = pt.Y;
                            }
                        }
                    }
                }
                float padLon = 1.3f; // 左右（経度）の余白を広めにして北海道の西側などが切れないようにする
                float padLat = 0.9f;
                minLon = tMinLon - padLon;
                maxLon = tMaxLon + padLon;
                minLat = tMinLat - padLat;
                maxLat = tMaxLat + padLat;
            }

            double cosLat = Math.Cos((minLat + maxLat) * 0.5 * Math.PI / 180.0);
            double spanX = (maxLon - minLon) * cosLat;
            double spanY = maxLat - minLat;
            double scale = Math.Min(rect.Width / spanX, rect.Height / spanY);
            double centerLon = (minLon + maxLon) * 0.5;
            double centerLat = (minLat + maxLat) * 0.5;

            PointF ToScreen(double lon, double lat)
            {
                float x = (float)(rect.X + rect.Width * 0.5 + (lon - centerLon) * cosLat * scale);
                float y = (float)(rect.Y + rect.Height * 0.5 - (lat - centerLat) * scale);
                return new PointF(x, y);
            }

            g.SetClip(rect);
            using (var normalBrush = new SolidBrush(Color.FromArgb(45, 135, 185)))
            using (var warnBrush = new SolidBrush(Color.FromArgb(245, 225, 110)))
            using (var borderPen = new Pen(Color.FromArgb(18, 55, 95), 1.0f))
            {
                foreach (var entry in _geoPolygons)
                {
                    Brush fillBrush = showWarn && warned.Contains(entry.Key) ? warnBrush : normalBrush;
                    foreach (PointF[] poly in entry.Value)
                    {
                        PointF[] screenPts = new PointF[poly.Length];
                        for (int i = 0; i < poly.Length; i++)
                        {
                            screenPts[i] = ToScreen(poly[i].X, poly[i].Y);
                        }
                        g.FillPolygon(fillBrush, screenPts);
                        g.DrawPolygon(borderPen, screenPts);
                    }
                }
            }

            if (showWarn && _model.Latitude > 0 && _model.Longitude > 0)
            {
                PointF hypoPt = ToScreen(_model.Longitude, _model.Latitude);
                using (var outlinePen = new Pen(Color.FromArgb(200, 30, 30), 7f))
                using (var innerPen = new Pen(Color.FromArgb(235, 190, 190), 3f))
                {
                    g.DrawLine(outlinePen, hypoPt.X - 12, hypoPt.Y - 12, hypoPt.X + 12, hypoPt.Y + 12);
                    g.DrawLine(outlinePen, hypoPt.X + 12, hypoPt.Y - 12, hypoPt.X - 12, hypoPt.Y + 12);
                    g.DrawLine(innerPen, hypoPt.X - 12, hypoPt.Y - 12, hypoPt.X + 12, hypoPt.Y + 12);
                    g.DrawLine(innerPen, hypoPt.X + 12, hypoPt.Y - 12, hypoPt.X - 12, hypoPt.Y + 12);
                }
            }
            g.ResetClip();
        }

        private void DrawTelopPanel(Graphics g, Rectangle rect)
        {
            using (var bgBrush = new SolidBrush(PanelBack))
            {
                g.FillRectangle(bgBrush, rect);
            }

            if (!_model.Active)
            {
                DrawIdle(g, rect);
            }
            else if (_model.Cancelled)
            {
                DrawCancelled(g, rect);
            }
            else
            {
                DrawAlert(g, rect);
            }
            DrawFeedStatus(g, rect);
        }

        private void DrawIdle(Graphics g, Rectangle rect)
        {
            bool anyConnected = _wolfx.State == FeedState.Connected || _p2p.State == FeedState.Connected;
            string message = anyConnected ? "緊急地震速報は発表されていません" : "回線に接続できていません（再接続中）";
            Color color = anyConnected ? Color.FromArgb(200, 215, 235) : Color.FromArgb(255, 190, 80);
            using (var font = new Font("Meiryo UI", 24, FontStyle.Bold))
            using (var brush = new SolidBrush(color))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString(message, font, brush, rect, sf);
            }
        }

        private void DrawCancelled(Graphics g, Rectangle rect)
        {
            using (var grayBrush = new SolidBrush(Color.FromArgb(95, 105, 125)))
            using (var titleFont = new Font("Meiryo UI", 28, FontStyle.Bold))
            using (var bodyFont = new Font("Meiryo UI", 24, FontStyle.Bold))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                Rectangle headerRect = new Rectangle(rect.X, rect.Y, rect.Width, 65);
                g.FillRectangle(grayBrush, headerRect);
                g.DrawString("緊急地震速報（警報）を取り消しました", titleFont, Brushes.White, headerRect, sf);

                Rectangle bodyRect = new Rectangle(rect.X + 20, rect.Y + 75, rect.Width - 40, rect.Height - 85);
                g.DrawString($"{_model.Hypocenter}の地震に関する警報は取り消されました", bodyFont, Brushes.White, bodyRect, sf);
            }
        }

        private void DrawAlert(Graphics g, Rectangle rect)
        {
            // 1段目：ヘッダーバー（本物は赤、訓練・テスト・リプレイは青で区別）
            Rectangle headerRect = new Rectangle(rect.X, rect.Y, rect.Width, 65);
            using (var headBrush = new SolidBrush(HeaderColor(_model.Kind)))
            using (var titleFont = new Font("Meiryo UI", 28, FontStyle.Bold))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.FillRectangle(headBrush, headerRect);
                g.DrawString(KindLabel(_model.Kind) + "緊急地震速報（警報）", titleFont, Brushes.White, headerRect, sf);
            }

            // 2段目：「〇〇で地震　　強い揺れに警戒」
            Rectangle subRect = new Rectangle(rect.X + 30, rect.Y + 75, rect.Width - 60, 48);
            using (var subFont = new Font("Meiryo UI", 24, FontStyle.Bold))
            using (var rightSf = new StringFormat { Alignment = StringAlignment.Far })
            {
                g.DrawString($"{_model.Hypocenter}で地震", subFont, Brushes.White, subRect.X, subRect.Y);
                g.DrawString("強い揺れに警戒", subFont, Brushes.White, subRect, rightSf);
            }

            // 3段目：対象地域リスト（残りエリアの縦方向中央に配置）
            Rectangle listRect = new Rectangle(rect.X + 20, rect.Y + 125, rect.Width - 40, rect.Height - 155); // 下は受信状態の表示用に空ける
            var displayAreas = AreaNames.BuildDisplayAreas(_model.RawAreas, _model.AreaKeys);
            DrawPrefectureList(g, listRect, displayAreas);
        }

        private void DrawPrefectureList(Graphics g, Rectangle rect, IReadOnlyList<string> prefs)
        {
            if (prefs.Count == 0) return;

            float fontSize = prefs.Count <= 4 ? 38f : (prefs.Count <= 10 ? 36f : (prefs.Count <= 18 ? 28f : 22f));

            int maxPerRow = 5;
            int totalRows = (int)Math.Ceiling((double)prefs.Count / maxPerRow);
            int balancedPerRow = (int)Math.Ceiling((double)prefs.Count / totalRows);

            string[] lines = new string[totalRows];
            for (int r = 0; r < totalRows; r++)
            {
                int startIdx = r * balancedPerRow;
                int count = Math.Min(balancedPerRow, prefs.Count - startIdx);
                lines[r] = string.Join("　", prefs.Skip(startIdx).Take(count));
            }

            // 一番長い行が枠幅に収まるまでフォントサイズを自動縮小
            float maxAllowedWidth = rect.Width - 20f;
            while (fontSize > 14f)
            {
                bool allFit = true;
                using (var testFont = new Font("Meiryo UI", fontSize, FontStyle.Bold))
                {
                    foreach (string line in lines)
                    {
                        if (g.MeasureString(line, testFont).Width > maxAllowedWidth)
                        {
                            allFit = false;
                            break;
                        }
                    }
                }
                if (allFit) break;
                fontSize -= 1.5f;
            }

            using (var font = new Font("Meiryo UI", fontSize, FontStyle.Bold))
            {
                float lineHeight = font.GetHeight(g);
                float lineSpacing = fontSize * 0.45f;
                float totalTextHeight = (lineHeight * totalRows) + (lineSpacing * (totalRows - 1));
                float startY = rect.Y + (rect.Height - totalTextHeight) / 2f;

                for (int r = 0; r < totalRows; r++)
                {
                    SizeF textSize = g.MeasureString(lines[r], font);
                    float drawX = rect.X + (rect.Width - textSize.Width) / 2f;
                    float drawY = startY + r * (lineHeight + lineSpacing);
                    g.DrawString(lines[r], font, Brushes.White, drawX, drawY);
                }
            }
        }

        /// <summary>右下に Wolfx / P2P それぞれの受信状態を出す（切断に気づけるように）</summary>
        private void DrawFeedStatus(Graphics g, Rectangle rect)
        {
            using (var font = new Font("Meiryo UI", 9f))
            {
                float x = rect.Right - 12;
                float y = rect.Bottom - 24;
                foreach (var feed in new[] { _p2p, _wolfx })
                {
                    string text = feed.State switch
                    {
                        FeedState.Connected => $"{feed.Name} 受信中",
                        FeedState.Connecting => $"{feed.Name} 接続中…",
                        _ => $"{feed.Name} 切断（再接続待ち）",
                    };
                    Color dot = feed.State switch
                    {
                        FeedState.Connected => Color.FromArgb(90, 210, 110),
                        FeedState.Connecting => Color.FromArgb(240, 200, 70),
                        _ => Color.FromArgb(235, 80, 80),
                    };
                    SizeF size = g.MeasureString(text, font);
                    x -= size.Width;
                    g.DrawString(text, font, Brushes.Gainsboro, x, y);
                    x -= 14;
                    using (var b = new SolidBrush(dot)) g.FillEllipse(b, x, y + 5, 10, 10);
                    x -= 14;
                }
            }
        }

        // ==========================================
        // 5. テスト＆リプレイ
        // ==========================================
        private async Task RunTestSimulationAsync()
        {
            string id = "test_" + DateTime.Now.Ticks;
            void Send(int serial, params string[] areas)
                => ApplyReport(new EewReport(id, serial, "Test", "千葉県北西部", 35.6, 140.1, areas, EewKind.Test, false, null));

            Send(1, "千葉県北西部", "東京都２３区", "神奈川県東部");
            await Task.Delay(3500);
            if (_model.EventId != id) return;
            Send(2, "埼玉県南部", "茨城県南部");
            await Task.Delay(2500);
            if (_model.EventId != id) return;
            Send(3, "栃木県南部", "群馬県南部");
        }

        /// <summary>
        /// P2P地震情報の履歴(約1週間分)から、直近の本物の警報を探して時間をあけて再生する。
        /// </summary>
        private async Task ReplayLatestAlertAsync()
        {
            try
            {
                string json = await Http.GetStringAsync("https://api.p2pquake.net/v2/history?codes=556&limit=100");
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return;

                string? targetId = null;
                var reports = new List<EewReport>();
                foreach (JsonElement item in doc.RootElement.EnumerateArray()) // 新しい順
                {
                    string raw = item.GetRawText();
                    var real = EewParsers.ParseP2P(raw);
                    if (real == null || real.Kind != EewKind.Real || real.IsCancel) continue;

                    targetId ??= real.EventId;
                    if (real.EventId != targetId)
                    {
                        if (reports.Count > 0) break;
                        continue;
                    }
                    var replay = EewParsers.ParseP2P(raw, asReplay: true);
                    if (replay != null) reports.Add(replay);
                    if (targetId.StartsWith("p2p:")) break; // eventId が無い電文は1件だけ
                }

                if (reports.Count == 0)
                {
                    MessageBox.Show("履歴（直近約1週間）に緊急地震速報（警報）が見つかりませんでした。", "リプレイ情報");
                    return;
                }

                reports.Sort((a, b) => a.Serial.CompareTo(b.Serial));
                ResetAlertState();
                int token = _replayToken;
                for (int i = 0; i < reports.Count; i++)
                {
                    if (token != _replayToken) return; // Rキーなどで中断された
                    ApplyReport(reports[i]);
                    if (i < reports.Count - 1) await Task.Delay(2500);
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("リプレイの取得に失敗", ex);
                MessageBox.Show($"履歴データの取得に失敗しました: {ex.Message}", "リプレイ情報");
            }
        }
    }
}
