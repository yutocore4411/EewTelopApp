using System;
using System.Collections;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Media;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace EewTelopApp
{
    public partial class Form1 : Form
    {
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern long mciSendString(string strCommand, StringBuilder? strReturn, int iReturnLength, IntPtr hwndCallback);

        private string _currentEewId = "";
        private string _hypocenterName = "";
        private double _hypoLat = 35.6;
        private double _hypoLon = 140.1;

        private ArrayList _warnedPrefectures = new ArrayList();
        private ArrayList _rawWarnedAreas = new ArrayList();

        private bool _isAlertActive = false;
        private bool _isPreRedTelop = false;

        private Hashtable _geoPolygons = new Hashtable();

        private CancellationTokenSource? _wsCts;
        private string _mp3Path = "";
        private string _wavPath = "";
        private SoundPlayer? _wavPlayer;
        private System.Windows.Forms.Timer _autoResetTimer;

        public Form1()
        {
            InitializeComponent();
            this.DoubleBuffered = true;
            this.ClientSize = new Size(1280, 360);
            this.Text = "緊急地震速報（警報）モニター [T: テスト / P: 12/18北海道東方沖実測 / R: リセット]";
            this.BackColor = Color.FromArgb(10, 35, 70);

            LoadJapanGeoJson("eew_area.geojson");

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            _mp3Path = Path.Combine(baseDir, "eew_alert.mp3");
            _wavPath = Path.Combine(baseDir, "eew_alert.wav");

            if (File.Exists(_wavPath))
            {
                _wavPlayer = new SoundPlayer(_wavPath);
                _wavPlayer.Load();
            }

            _autoResetTimer = new System.Windows.Forms.Timer();
            _autoResetTimer.Interval = 180000;
            _autoResetTimer.Tick += (s, e) => ResetAlertState();

            this.KeyPreview = true;
            this.KeyDown += async (s, e) =>
            {
                if (e.KeyCode == Keys.T) await RunTestSimulationAsync();
                else if (e.KeyCode == Keys.P) await ReplayRealHokkaido20261218Async();
                else if (e.KeyCode == Keys.R) ResetAlertState();
            };

            this.Load += (s, e) =>
            {
                _wsCts = new CancellationTokenSource();
                _ = ConnectWolfxWebSocketAsync(_wsCts.Token);
                _ = ConnectP2PWebSocketAsync(_wsCts.Token);
            };

            this.FormClosing += (s, e) =>
            {
                StopSound();
                _wsCts?.Cancel();
            };
        }

        private void PlayAlertSound()
        {
            if (File.Exists(_mp3Path))
            {
                try
                {
                    mciSendString("close eew_sound", null, 0, IntPtr.Zero);
                    mciSendString($"open \"{_mp3Path}\" type mpegvideo alias eew_sound", null, 0, IntPtr.Zero);
                    mciSendString("play eew_sound from 0", null, 0, IntPtr.Zero);
                    return;
                }
                catch { }
            }
            if (_wavPlayer != null)
            {
                try { _wavPlayer.Play(); } catch { }
            }
        }

        private void StopSound()
        {
            try { mciSendString("close eew_sound", null, 0, IntPtr.Zero); } catch { }
            try { _wavPlayer?.Stop(); } catch { }
        }

        private void ResetAlertState()
        {
            _autoResetTimer.Stop();
            StopSound();
            _isAlertActive = false;
            _isPreRedTelop = false;
            _currentEewId = "";
            _warnedPrefectures.Clear();
            _rawWarnedAreas.Clear();
            this.Invalidate();
        }

        // ==========================================
        // 1. 気象庁 府県予報区GeoJSON（eew_area.geojson）読み込み
        // ==========================================
        private void LoadJapanGeoJson(string filePath)
        {
            string fullPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, filePath);
            if (!File.Exists(fullPath)) return;

            try
            {
                string json = File.ReadAllText(fullPath, Encoding.UTF8);
                using (JsonDocument doc = JsonDocument.Parse(json))
                {
                    if (!doc.RootElement.TryGetProperty("features", out JsonElement features)) return;

                    foreach (JsonElement feature in features.EnumerateArray())
                    {
                        string rawName = "";
                        if (feature.TryGetProperty("properties", out JsonElement props))
                        {
                            foreach (JsonProperty prop in props.EnumerateObject())
                            {
                                if (prop.Value.ValueKind == JsonValueKind.String)
                                {
                                    string val = prop.Value.GetString() ?? "";
                                    if (Regex.IsMatch(val, @"[\u4E00-\u9FAF]"))
                                    {
                                        rawName = val;
                                        break;
                                    }
                                }
                            }
                        }

                        string areaKey = NormalizeForecastAreaName(rawName);
                        if (string.IsNullOrEmpty(areaKey)) continue;

                        if (!feature.TryGetProperty("geometry", out JsonElement geom)) continue;
                        string geomType = geom.GetProperty("type").GetString() ?? "";
                        JsonElement coords = geom.GetProperty("coordinates");

                        if (!_geoPolygons.ContainsKey(areaKey))
                        {
                            _geoPolygons[areaKey] = new ArrayList();
                        }

                        if (geomType == "Polygon")
                        {
                            AddPolygonRings(areaKey, coords);
                        }
                        else if (geomType == "MultiPolygon")
                        {
                            foreach (JsonElement poly in coords.EnumerateArray())
                            {
                                AddPolygonRings(areaKey, poly);
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private void AddPolygonRings(string areaKey, JsonElement polygonCoords)
        {
            if (polygonCoords.GetArrayLength() == 0) return;
            JsonElement outerRing = polygonCoords[0];

            ArrayList pts = new ArrayList();
            foreach (JsonElement coord in outerRing.EnumerateArray())
            {
                if (coord.GetArrayLength() >= 2)
                {
                    float lon = (float)coord[0].GetDouble();
                    float lat = (float)coord[1].GetDouble();
                    pts.Add(new PointF(lon, lat));
                }
            }

            if (pts.Count >= 3)
            {
                ArrayList? list = _geoPolygons[areaKey] as ArrayList;
                list?.Add((PointF[])pts.ToArray(typeof(PointF)));
            }
        }

        private string NormalizeForecastAreaName(string areaName)
        {
            if (string.IsNullOrWhiteSpace(areaName)) return "";

            if (areaName == "北海道道東") return "北海道東部";
            if (areaName == "北海道道央") return "北海道中部";
            if (areaName == "北海道道南") return "北海道南部";
            if (areaName == "北海道道北") return "北海道北部";

            if (Regex.IsMatch(areaName, @"^(根室|釧路|十勝|網走|北見|紋別)")) return "北海道東部";
            if (Regex.IsMatch(areaName, @"^(石狩|空知|後志|胆振|日高)")) return "北海道中部";
            if (Regex.IsMatch(areaName, @"^(渡島|檜山|奥尻)")) return "北海道南部";
            if (Regex.IsMatch(areaName, @"^(上川|留萌|宗谷|利尻|礼文)")) return "北海道北部";

            var match = Regex.Match(areaName, @"^(東京都|大阪府|京都府|.{2,3}県)");
            if (match.Success)
            {
                string full = match.Value;
                return full.Substring(0, full.Length - 1);
            }
            return areaName;
        }

        // ==========================================
        // 2. Wolfx API WebSocket受信
        // ==========================================
        private async Task ConnectWolfxWebSocketAsync(CancellationToken token)
        {
            var uri = new Uri("wss://ws-api.wolfx.jp/jma_eew");
            while (!token.IsCancellationRequested)
            {
                using (var ws = new ClientWebSocket())
                {
                    try
                    {
                        await ws.ConnectAsync(uri, token);
                        byte[] buffer = new byte[16384];
                        var segment = new ArraySegment<byte>(buffer);

                        while (ws.State == WebSocketState.Open && !token.IsCancellationRequested)
                        {
                            var result = await ws.ReceiveAsync(segment, token);
                            if (result.MessageType == WebSocketMessageType.Close) break;

                            string jsonStr = Encoding.UTF8.GetString(buffer, 0, result.Count);
                            ProcessWolfxJson(jsonStr);
                        }
                    }
                    catch
                    {
                        await Task.Delay(3000, token);
                    }
                }
            }
        }
        private void ProcessWolfxJson(string jsonStr)
        {
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(jsonStr))
                {
                    JsonElement root = doc.RootElement;
                    if (!root.TryGetProperty("EventID", out JsonElement idElem)) return;
                    string id = idElem.GetString() ?? "";
                    if (string.IsNullOrEmpty(id)) return;
                    if (root.TryGetProperty("isCancel", out JsonElement cancelElem) && cancelElem.GetBoolean())
                    {
                        if (_currentEewId == id && this.IsHandleCreated)
                        {
                            this.Invoke((Action)(() => ResetAlertState()));
                        }
                        return;
                    }
                    bool isWarn = root.TryGetProperty("isWarn", out JsonElement warnElem) && warnElem.GetBoolean();
                    if (!isWarn) return;
                    string hypoName = root.TryGetProperty("Hypocenter", out JsonElement hypoElem) ? (hypoElem.GetString() ?? "不明") : "不明";
                    double lat = root.TryGetProperty("Latitude", out JsonElement latElem) && latElem.ValueKind == JsonValueKind.Number ? latElem.GetDouble() : 0;
                    double lon = root.TryGetProperty("Longitude", out JsonElement lonElem) && lonElem.ValueKind == JsonValueKind.Number ? lonElem.GetDouble() : 0;
                    ArrayList rawAreas = new ArrayList();
                    if (root.TryGetProperty("WarnArea", out JsonElement warnAreaElem) && warnAreaElem.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement area in warnAreaElem.EnumerateArray())
                        {
                            string areaName = area.ValueKind == JsonValueKind.String
                            ? (area.GetString() ?? "")
                            : (area.TryGetProperty("Chiiki", out JsonElement cElem) ? (cElem.GetString() ?? "") : "");
                            if (!string.IsNullOrEmpty(areaName)) rawAreas.Add(areaName);
                        }
                    }
                    TriggerOrUpdateAlert(id, hypoName, lat, lon, (string[])rawAreas.ToArray(typeof(string)));
                }
            }
            catch { }
        }
        // ==========================================
        // 3. P2P地震情報 WebSocket受信
        // ==========================================
        private async Task ConnectP2PWebSocketAsync(CancellationToken token)
        {
            var uri = new Uri("wss://api.p2pquake.net/v2/ws");
            while (!token.IsCancellationRequested)
            {
                using (var ws = new ClientWebSocket())
                {
                    try
                    {
                        await ws.ConnectAsync(uri, token);
                        byte[] buffer = new byte[16384];
                        var segment = new ArraySegment<byte>(buffer);
                        while (ws.State == WebSocketState.Open && !token.IsCancellationRequested)
                        {
                            var result = await ws.ReceiveAsync(segment, token);
                            if (result.MessageType == WebSocketMessageType.Close) break;
                            string jsonStr = Encoding.UTF8.GetString(buffer, 0, result.Count);
                            ProcessP2PJson(jsonStr);
                        }
                    }
                    catch
                    {
                        await Task.Delay(3000, token);
                    }
                }
            }
        }
        private void ProcessP2PJson(string jsonStr)
        {
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(jsonStr))
                {
                    JsonElement root = doc.RootElement;
                    if (!root.TryGetProperty("code", out JsonElement codeElem)) return;
                    if (codeElem.GetInt32() != 556) return;
                    if (root.TryGetProperty("cancelled", out JsonElement cancelElem) && cancelElem.GetBoolean())
                    {
                        if (this.IsHandleCreated)
                        {
                            this.Invoke((Action)(() => ResetAlertState()));
                        }
                        return;
                    }
                    string id = root.TryGetProperty("id", out JsonElement idElem) ? (idElem.GetString() ?? "") : "";
                    string hypoName = "不明";
                    double lat = 0, lon = 0;
                    if (root.TryGetProperty("earthquake", out JsonElement eqElem) &&
                    eqElem.TryGetProperty("hypocenter", out JsonElement hypoElem))
                    {
                        if (hypoElem.TryGetProperty("name", out JsonElement nameElem))
                            hypoName = nameElem.GetString() ?? "不明";
                        if (hypoElem.TryGetProperty("latitude", out JsonElement latElem) && latElem.ValueKind == JsonValueKind.Number)
                            lat = latElem.GetDouble();
                        if (hypoElem.TryGetProperty("longitude", out JsonElement lonElem) && lonElem.ValueKind == JsonValueKind.Number)
                            lon = lonElem.GetDouble();
                    }
                    ArrayList rawAreas = new ArrayList();
                    if (root.TryGetProperty("areas", out JsonElement areasElem) && areasElem.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement area in areasElem.EnumerateArray())
                        {
                            if (area.TryGetProperty("name", out JsonElement areaNameElem))
                            {
                                string areaName = areaNameElem.GetString() ?? "";
                                if (!string.IsNullOrEmpty(areaName)) rawAreas.Add(areaName);
                            }
                        }
                    }
                    TriggerOrUpdateAlert(id, hypoName, lat, lon, (string[])rawAreas.ToArray(typeof(string)));
                }
            }
            catch { }
        }
        // ==========================================
        // 4. 警報発令・先行赤テロップ・続報更新の共通制御
        // ==========================================
        private void TriggerOrUpdateAlert(string id, string hypoName, double lat, double lon, string[] rawAreas)
        {
            if (!this.IsHandleCreated) return;
            this.Invoke((Action)(async () =>
            {
                bool isFirstReport = (_currentEewId != id);
                if (isFirstReport)
                {
                    _currentEewId = id;
                    _warnedPrefectures.Clear();
                    _rawWarnedAreas.Clear();
                    _isAlertActive = true;
                    _isPreRedTelop = true;
                    PlayAlertSound();
                }
                _hypocenterName = hypoName;
                if (lat > 0 && lon > 0)
                {
                    _hypoLat = lat;
                    _hypoLon = lon;
                }
                foreach (string raw in rawAreas)
                {
                    if (!_rawWarnedAreas.Contains(raw))
                    {
                        _rawWarnedAreas.Add(raw);
                    }
                    string areaKey = NormalizeForecastAreaName(raw);
                    if (!string.IsNullOrEmpty(areaKey) && !_warnedPrefectures.Contains(areaKey))
                    {
                        _warnedPrefectures.Add(areaKey);
                    }
                }
                _autoResetTimer.Stop();
                _autoResetTimer.Start();
                this.Invalidate();
                if (isFirstReport)
                {
                    await Task.Delay(1500);
                    if (_currentEewId == id && _isAlertActive)
                    {
                        _isPreRedTelop = false;
                        this.Invalidate();
                    }
                }
            }));
        }
        // ==========================================
        // 5. 画面描画
        // ==========================================
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (_isAlertActive && _isPreRedTelop)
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
        private void DrawPreRedTelop(Graphics g)
        {
            using (var bgBrush = new SolidBrush(Color.FromArgb(10, 32, 68)))
            {
                g.FillRectangle(bgBrush, this.ClientRectangle);
            }
            int boxW = 420;
            int boxH = 74;
            int x = (this.ClientSize.Width - boxW) / 2;
            int y = (this.ClientSize.Height - boxH) / 2;
            Rectangle rect = new Rectangle(x, y, boxW, boxH);
            using (var redBrush = new SolidBrush(Color.FromArgb(215, 15, 20)))
            using (var whitePen = new Pen(Color.White, 3.5f))
            using (var font = new Font("Meiryo UI", 32, FontStyle.Bold))
            {
                g.FillRectangle(redBrush, rect);
                g.DrawRectangle(whitePen, rect);
                StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("緊急地震速報", font, Brushes.White, rect, sf);
            }
        }
        private void DrawMapArea(Graphics g, Rectangle rect)
        {
            using (var seaBrush = new SolidBrush(Color.FromArgb(12, 48, 95)))
            {
                g.FillRectangle(seaBrush, rect);
            }
            if (_geoPolygons.Count == 0) return;
            float minLon = 128.0f, maxLon = 146.5f;
            float minLat = 30.0f, maxLat = 45.8f;
            if (_isAlertActive && _warnedPrefectures.Count > 0)
            {
                float tMinLon = (float)_hypoLon, tMaxLon = (float)_hypoLon;
                float tMinLat = (float)_hypoLat, tMaxLat = (float)_hypoLat;
                foreach (string areaKey in _warnedPrefectures)
                {
                    if (!_geoPolygons.ContainsKey(areaKey)) continue;
                    ArrayList? polyList = _geoPolygons[areaKey] as ArrayList;
                    if (polyList == null) continue;
                    foreach (PointF[] poly in polyList)
                    {
                        foreach (PointF pt in poly)
                        {
                            if (Math.Abs(pt.X - _hypoLon) < 6.0 && Math.Abs(pt.Y - _hypoLat) < 6.0)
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
            double scaleX = rect.Width / spanX;
            double scaleY = rect.Height / spanY;
            double scale = Math.Min(scaleX, scaleY);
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
                foreach (DictionaryEntry entry in _geoPolygons)
                {
                    string areaKey = entry.Key?.ToString() ?? "";
                    bool isWarned = _isAlertActive && _warnedPrefectures.Contains(areaKey);
                    Brush fillBrush = isWarned ? warnBrush : normalBrush;
                    ArrayList? polyList = entry.Value as ArrayList;
                    if (polyList == null) continue;
                    foreach (PointF[] poly in polyList)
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
            if (_isAlertActive && _hypoLat > 0 && _hypoLon > 0)
            {
                PointF hypoPt = ToScreen(_hypoLon, _hypoLat);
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
            using (var bgBrush = new SolidBrush(Color.FromArgb(10, 32, 68)))
            {
                g.FillRectangle(bgBrush, rect);
            }

            if (!_isAlertActive)
            {
                using (var font = new Font("Meiryo UI", 24, FontStyle.Bold))
                using (var brush = new SolidBrush(Color.FromArgb(200, 215, 235)))
                {
                    StringFormat centerSf = new StringFormat
                    {
                        Alignment = StringAlignment.Center,
                        LineAlignment = StringAlignment.Center
                    };
                    g.DrawString("緊急地震速報は発表されていません", font, brush, rect, centerSf);
                }
                return;
            }


            // 1段目：赤いヘッダーバー「緊急地震速報（警報）」
            Rectangle headerRect = new Rectangle(rect.X, rect.Y, rect.Width, 65);
            using (var redBrush = new SolidBrush(Color.FromArgb(190, 20, 25)))
            using (var titleFont = new Font("Meiryo UI", 28, FontStyle.Bold))
            {
                g.FillRectangle(redBrush, headerRect);
                StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("緊急地震速報（警報）", titleFont, Brushes.White, headerRect, sf);
            }

            // 2段目：サブヘッダー「〇〇で地震　　強い揺れに警戒」（少しだけサイズアップして視認性向上）
            Rectangle subRect = new Rectangle(rect.X + 30, rect.Y + 75, rect.Width - 60, 48);
            using (var subFont = new Font("Meiryo UI", 24, FontStyle.Bold))
            {
                g.DrawString($"{_hypocenterName}で地震", subFont, Brushes.White, subRect.X, subRect.Y);
                StringFormat rightSf = new StringFormat { Alignment = StringAlignment.Far };
                g.DrawString("強い揺れに警戒", subFont, Brushes.White, subRect, rightSf);
            }

            // 3段目：対象地域リスト（下の余白をなくすため、残りエリア全体の縦方向中央に配置）
            Rectangle listRect = new Rectangle(rect.X + 20, rect.Y + 125, rect.Width - 40, rect.Height - 135);
            string[] displayArray = BuildSmartDisplayAreas();
            DrawPrefectureList(g, listRect, displayArray);
        }
        private string[] BuildSmartDisplayAreas()
        {
            if (_rawWarnedAreas.Count >= 5)
            {
                return (string[])_warnedPrefectures.ToArray(typeof(string));
            }
            Hashtable regionDefinitions = new Hashtable();
            regionDefinitions["根室地方"] = new string[] { "根室地方北部", "根室地方中部", "根室地方南部" };
            regionDefinitions["釧路地方"] = new string[] { "釧路地方北部", "釧路地方中南部" };
            regionDefinitions["十勝地方"] = new string[] { "十勝地方北部", "十勝地方中部", "十勝地方南部" };
            regionDefinitions["日高地方"] = new string[] { "日高地方西部", "日高地方中部", "日高地方東部" };
            regionDefinitions["胆振地方"] = new string[] { "胆振地方西部", "胆振地方中東部" };
            regionDefinitions["石狩地方"] = new string[] { "石狩地方北部", "石狩地方中部", "石狩地方南部" };
            regionDefinitions["空知地方"] = new string[] { "空知地方北部", "空知地方中部", "空知地方南部" };
            regionDefinitions["後志地方"] = new string[] { "後志地方北部", "後志地方東部", "後志地方西部" };
            regionDefinitions["上川地方"] = new string[] { "上川地方北部", "上川地方中部", "上川地方南部" };
            regionDefinitions["留萌地方"] = new string[] { "留萌地方中北部", "留萌地方南部" };
            regionDefinitions["宗谷地方"] = new string[] { "宗谷地方北部", "宗谷地方南部" };
            regionDefinitions["渡島地方"] = new string[] { "渡島地方北部", "渡島地方東部", "渡島地方西部" };
            ArrayList result = new ArrayList();
            ArrayList consumed = new ArrayList();
            foreach (DictionaryEntry entry in regionDefinitions)
            {
                string regionName = entry.Key?.ToString() ?? "";
                string[]? requiredAreas = entry.Value as string[];
                if (requiredAreas == null || requiredAreas.Length == 0) continue;
                bool allMatched = true;
                foreach (string req in requiredAreas)
                {
                    if (!_rawWarnedAreas.Contains(req))
                    {
                        allMatched = false;
                        break;
                    }
                }
                if (allMatched)
                {
                    result.Add(regionName);
                    foreach (string req in requiredAreas)
                    {
                        consumed.Add(req);
                    }
                }
            }
            foreach (string raw in _rawWarnedAreas)
            {
                if (!consumed.Contains(raw) && !result.Contains(raw))
                {
                    result.Add(raw);
                }
            }
            return (string[])result.ToArray(typeof(string));
        }
        private void DrawPrefectureList(Graphics g, Rectangle rect, string[] prefs)
        {
            if (prefs.Length == 0) return;

            // 基本の文字サイズ
            float fontSize = prefs.Length <= 4 ? 38f : (prefs.Length <= 10 ? 36f : (prefs.Length <= 18 ? 28f : 22f));

            int maxPerRow = 5;
            int totalRows = (int)Math.Ceiling((double)prefs.Length / maxPerRow);
            int balancedPerRow = (int)Math.Ceiling((double)prefs.Length / totalRows);

            // 全行のテキストを先に作成し、一番長い行が枠幅（rect.Width - 20）に収まるまでフォントサイズを自動縮小
            string[] lines = new string[totalRows];
            for (int r = 0; r < totalRows; r++)
            {
                int startIdx = r * balancedPerRow;
                int count = Math.Min(balancedPerRow, prefs.Length - startIdx);
                lines[r] = string.Join("　", prefs, startIdx, count);
            }

            float maxAllowedWidth = rect.Width - 20f;
            while (fontSize > 14f)
            {
                using (var testFont = new Font("Meiryo UI", fontSize, FontStyle.Bold))
                {
                    bool allFit = true;
                    foreach (string line in lines)
                    {
                        if (g.MeasureString(line, testFont).Width > maxAllowedWidth)
                        {
                            allFit = false;
                            break;
                        }
                    }
                    if (allFit) break;
                }
                fontSize -= 1.5f; // はみ出す場合は1.5ptずつ縮小して再計測
            }

            // 確定した最適なフォントサイズで縦方向中央揃え描画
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

        // ==========================================
        // 6. テスト＆12/18実測リプレイ
        // ==========================================
        private async Task RunTestSimulationAsync()
        {
            string testId = "test_" + DateTime.Now.Ticks;
            ProcessWolfxJson($@"{{""EventID"":""{testId}"",""isWarn"":true,""isCancel"":false,""Hypocenter"":""千葉県北西部"",""Latitude"":35.6,""Longitude"":140.1,""WarnArea"":[""千葉県北西部"",""東京都２３区"",""神奈川県東部""]}}");
            await Task.Delay(3500);
            if (_currentEewId != testId) return;
            ProcessWolfxJson($@"{{""EventID"":""{testId}"",""isWarn"":true,""isCancel"":false,""Hypocenter"":""千葉県北西部"",""Latitude"":35.6,""Longitude"":140.1,""WarnArea"":[""埼玉県南部"",""茨城県南部""]}}");
            await Task.Delay(2500);
            if (_currentEewId != testId) return;
            ProcessWolfxJson($@"{{""EventID"":""{testId}"",""isWarn"":true,""isCancel"":false,""Hypocenter"":""千葉県北西部"",""Latitude"":35.6,""Longitude"":140.1,""WarnArea"":[""栃木県南部"",""群馬県南部""]}}");
        }
        private async Task ReplayRealHokkaido20261218Async()
        {
            try
            {
                using (var http = new HttpClient())
                {
                    string url = "https://" + "api.p2pquake.net" + "/v2/history?codes=556&limit=50";
                    string responseJson = await http.GetStringAsync(url);
                    using (JsonDocument doc = JsonDocument.Parse(responseJson))
                    {
                        if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
                        ArrayList targetReports = new ArrayList();
                        foreach (JsonElement item in doc.RootElement.EnumerateArray())
                        {
                            string timeStr = item.TryGetProperty("time", out JsonElement tElem) ? (tElem.GetString() ?? "") : "";
                            string hypoName = "";
                            if (item.TryGetProperty("earthquake", out JsonElement eqElem) &&
                            eqElem.TryGetProperty("hypocenter", out JsonElement hypoElem) &&
                            hypoElem.TryGetProperty("name", out JsonElement nElem))
                            {
                                hypoName = nElem.GetString() ?? "";
                            }
                            if (timeStr.StartsWith("2026/12/18 21:55") && hypoName.Contains("北海道東方沖"))
                            {
                                targetReports.Add(item.GetRawText());
                            }
                        }
                        if (targetReports.Count == 0)
                        {
                            MessageBox.Show("API履歴から12/18 21:55の北海道東方沖の電文が見つかりませんでした。", "リプレイ情報");
                            return;
                        }
                        targetReports.Reverse();
                        ResetAlertState();
                        for (int i = 0; i < targetReports.Count; i++)
                        {
                            string rawReport = targetReports[i]?.ToString() ?? "";
                            if (!string.IsNullOrEmpty(rawReport))
                            {
                                ProcessP2PJson(rawReport);
                            }
                            if (i < targetReports.Count - 1)
                            {
                                await Task.Delay(2500);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"実測データの取得に失敗しました: {ex.Message}");
            }
        }
    }
}
