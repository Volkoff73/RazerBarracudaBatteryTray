using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Media;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace BarracudaBatteryTray
{
    static class Program
    {
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        const string AppName = "BarracudaBatteryTray";
        const string RunRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        const int TimerTickMs = 10000;
        const int ConnectedPollMs = 30000;
        static readonly TimeSpan SleepCacheDuration = TimeSpan.FromMinutes(2);

        const long MaxLogBytes = 128 * 1024;
        const int KeepLogLines = 400;

        // Hand-tuned Apple SF-style 4x7 glyphs for 16x16 tray icons:
        // '#' = 100% solid pixel, '+' = 60% corner anti-aliasing for smooth Apple curves without blur.
        static readonly Dictionary<char, string[]> Glyphs4x7 = new Dictionary<char, string[]>
        {
            { '0', new[] { "+##+", "#..#", "#..#", "#..#", "#..#", "#..#", "+##+" } },
            { '1', new[] { ".+#", "##.", ".#.", ".#.", ".#.", ".#.", "###" } },
            { '2', new[] { "+##+", "#..#", "...#", "..#.", ".#..", "#...", "####" } },
            { '3', new[] { "+##+", "#..#", "...#", ".##+", "...#", "#..#", "+##+" } },
            { '4', new[] { "..#.", ".##.", "#.#.", "#.#.", "####", "..#.", "..#." } },
            { '5', new[] { "####", "#...", "###+", "...#", "...#", "#..#", "+##+" } },
            { '6', new[] { "+##+", "#...", "###+", "#..#", "#..#", "#..#", "+##+" } },
            { '7', new[] { "####", "...#", "..#.", "..#.", ".#..", ".#..", ".#.." } },
            { '8', new[] { "+##+", "#..#", "#..#", "+##+", "#..#", "#..#", "+##+" } },
            { '9', new[] { "+##+", "#..#", "#..#", "+###", "...#", "..#.", "+##." } },
            { '-', new[] { "...", "...", "...", "###", "...", "...", "..." } }
        };

        // Compact 3x7 glyphs used when rendering 3-digit "100" inside the 13px pill body
        static readonly Dictionary<char, string[]> GlyphsCompact = new Dictionary<char, string[]>
        {
            { '1', new[] { ".#", "##", ".#", ".#", ".#", ".#", ".#" } },
            { '0', new[] { "+#+", "#.#", "#.#", "#.#", "#.#", "#.#", "+#+" } }
        };

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--once")
            {
                string status;
                BatteryReading r = BarracudaProtocol.Read(out status);
                if (r != null)
                {
                    Console.WriteLine("OK: {0}% ({1} mV){2}", r.Percent, r.Millivolts, r.Charging ? " [Charging]" : "");
                    return 0;
                }
                Console.WriteLine("OFFLINE: " + status);
                return 1;
            }

            bool createdNew;
            using (var mutex = new Mutex(true, @"Local\BarracudaBatteryTray_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    return 0;
                }

                SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayContext());
                return 0;
            }
        }

        enum IconStyle
        {
            ApplePillNumber = 0, // Bottom row of Apple reference: iOS battery pill with number inside
            AppleClassicBar = 1  // Top row of Apple reference: macOS/iOS battery outline with colored bar & bolt
        }

        sealed class TrayContext : ApplicationContext
        {
            readonly NotifyIcon trayIcon;
            readonly ToolStripMenuItem statusItem;
            readonly ToolStripMenuItem detailItem;
            readonly ToolStripMenuItem refreshItem;
            readonly ToolStripMenuItem stylePillItem;
            readonly ToolStripMenuItem styleBarItem;
            readonly ToolStripMenuItem autostartItem;
            readonly System.Windows.Forms.Timer pollTimer;
            readonly Control uiInvoker;
            readonly object pollLock = new object();
            readonly List<int> recentMillivolts = new List<int>(5);

            Icon currentIcon;
            IntPtr currentHIcon;
            ToastNotificationForm activeToast;
            bool polling;
            DateTime nextPollUtc = DateTime.MinValue;

            IconStyle iconStyle;
            int displayedPercent = -1;
            int lastKnownMillivolts = 0;
            DateTime lastGoodReadingUtc = DateTime.MinValue;

            bool isChargingSticky;
            bool forceUpdateAfterCharge;
            int notChargingStreak;
            const int NotChargingChecksToRelease = 2;

            int lastAlertLevel = -1;
            string lastLoggedSummary;

            public TrayContext()
            {
                uiInvoker = new Control();
                var unused = uiInvoker.Handle;

                LoadState(out displayedPercent, out iconStyle);

                statusItem = new ToolStripMenuItem("Razer Barracuda X: проверка...") { Enabled = false };
                detailItem = new ToolStripMenuItem("Напряжение: —") { Enabled = false };

                refreshItem = new ToolStripMenuItem("Обновить сейчас", null, (s, e) => TriggerPoll(true));

                var styleMenu = new ToolStripMenuItem("Стиль иконки (Apple)");
                stylePillItem = new ToolStripMenuItem("Apple iOS (с цифрой внутри)", null, (s, e) => SetIconStyle(IconStyle.ApplePillNumber))
                {
                    Checked = iconStyle == IconStyle.ApplePillNumber
                };
                styleBarItem = new ToolStripMenuItem("Apple macOS (классическая полоска)", null, (s, e) => SetIconStyle(IconStyle.AppleClassicBar))
                {
                    Checked = iconStyle == IconStyle.AppleClassicBar
                };
                styleMenu.DropDownItems.Add(stylePillItem);
                styleMenu.DropDownItems.Add(styleBarItem);

                autostartItem = new ToolStripMenuItem("Запускать с Windows", null, ToggleAutostart);
                autostartItem.Checked = IsAutostartEnabled();

                var exitItem = new ToolStripMenuItem("Выход", null, (s, e) => ExitApp());

                var menu = new ContextMenuStrip();
                menu.Items.Add(statusItem);
                menu.Items.Add(detailItem);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(refreshItem);
                menu.Items.Add(styleMenu);
                menu.Items.Add(autostartItem);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(exitItem);

                trayIcon = new NotifyIcon
                {
                    ContextMenuStrip = menu,
                    Text = "Razer Barracuda X: проверка...",
                    Visible = false
                };
                trayIcon.DoubleClick += (s, e) => TriggerPoll(true);

                RenderCurrentIcon(null, false, false);
                trayIcon.Visible = true;
                LogState("Запуск приложения");

                SystemEvents.PowerModeChanged += OnPowerModeChanged;

                pollTimer = new System.Windows.Forms.Timer { Interval = TimerTickMs };
                pollTimer.Tick += (s, e) =>
                {
                    if (DateTime.UtcNow >= nextPollUtc)
                        TriggerPoll(false);
                };
                pollTimer.Start();

                TriggerPoll(true);
            }

            void SetIconStyle(IconStyle newStyle)
            {
                iconStyle = newStyle;
                stylePillItem.Checked = iconStyle == IconStyle.ApplePillNumber;
                styleBarItem.Checked = iconStyle == IconStyle.AppleClassicBar;
                SaveState(displayedPercent, iconStyle);

                bool sleeping = lastGoodReadingUtc != DateTime.MinValue && (DateTime.UtcNow - lastGoodReadingUtc) >= TimeSpan.FromSeconds(45);
                if (displayedPercent >= 0)
                    RenderCurrentIcon(displayedPercent, isChargingSticky, sleeping);
                else
                    RenderCurrentIcon(null, false, false);
            }

            void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
            {
                if (e.Mode == PowerModes.Resume)
                {
                    LogState("Выход ПК из сна — внеплановый опрос");
                    Task.Delay(2500).ContinueWith(_ => TriggerPoll(true));
                }
            }

            void TriggerPoll(bool manual)
            {
                lock (pollLock)
                {
                    if (polling) return;
                    polling = true;
                }
                if (uiInvoker.IsHandleCreated && !uiInvoker.IsDisposed)
                {
                    uiInvoker.BeginInvoke((Action)(() => refreshItem.Enabled = false));
                }

                Task.Run(() =>
                {
                    string status;
                    BatteryReading reading = null;
                    try
                    {
                        reading = BarracudaProtocol.Read(out status);
                    }
                    catch (Exception ex)
                    {
                        status = "Ошибка: " + ex.Message;
                    }

                    ApplyResultOnUi(reading, status, manual);
                });
            }

            void ApplyResultOnUi(BatteryReading reading, string status, bool manual)
            {
                if (uiInvoker.IsDisposed || !uiInvoker.IsHandleCreated) return;
                uiInvoker.BeginInvoke((Action)(() =>
                {
                    lock (pollLock) { polling = false; }
                    refreshItem.Enabled = true;
                    autostartItem.Checked = IsAutostartEnabled();

                    if (reading != null)
                    {
                        nextPollUtc = DateTime.UtcNow.AddMilliseconds(ConnectedPollMs - 1500);
                        lastGoodReadingUtc = DateTime.UtcNow;

                        bool charging = EvaluateCharging(reading);

                        if (charging)
                        {
                            forceUpdateAfterCharge = true;
                            int? shown = displayedPercent >= 0 ? (int?)displayedPercent : 100;
                            RenderCurrentIcon(shown, true, false);

                            string pctInfo = displayedPercent >= 0
                                ? string.Format("было {0}%", displayedPercent)
                                : "идёт зарядка";
                            statusItem.Text = displayedPercent >= 0
                                ? string.Format("Зарядка · было {0}%", displayedPercent)
                                : "Зарядка";
                            detailItem.Text = string.Format("Напряжение: {0:0.00} В ({1} мВ)", reading.Millivolts / 1000.0, reading.Millivolts);

                            string tip = displayedPercent >= 0
                                ? string.Format("Razer Barracuda X — Зарядка, было {0}%", displayedPercent)
                                : "Razer Barracuda X — Зарядка";
                            SetTooltip(tip);
                            LogState(string.Format("Зарядка: {0}, {1} мВ", pctInfo, reading.Millivolts));

                            lastAlertLevel = -1;
                        }
                        else
                        {
                            int smoothedMv = SmoothMillivolts(reading.Millivolts);
                            int rawPercent = BarracudaProtocol.ToPercent(smoothedMv);

                            if (displayedPercent < 0 || manual || forceUpdateAfterCharge || Math.Abs(rawPercent - displayedPercent) >= 2)
                            {
                                displayedPercent = rawPercent;
                                forceUpdateAfterCharge = false;
                                SaveState(displayedPercent, iconStyle);
                            }
                            lastKnownMillivolts = smoothedMv;

                            RenderCurrentIcon(displayedPercent, false, false);

                            statusItem.Text = string.Format("Заряд: {0}% ({1})", displayedPercent, GetLevelDescription(displayedPercent));
                            detailItem.Text = string.Format("Напряжение: {0:0.00} В ({1} мВ)", smoothedMv / 1000.0, smoothedMv);

                            string tip = string.Format("Razer Barracuda X — Заряд: {0}%", displayedPercent);
                            SetTooltip(tip);
                            LogState(string.Format("Заряд: {0}% ({1} мВ)", displayedPercent, smoothedMv));

                            CheckBatteryAlerts(displayedPercent);
                        }
                    }
                    else
                    {
                        nextPollUtc = DateTime.UtcNow.AddMilliseconds(TimerTickMs - 1000);

                        bool withinSleepCache = displayedPercent >= 0
                            && lastGoodReadingUtc != DateTime.MinValue
                            && (DateTime.UtcNow - lastGoodReadingUtc) < SleepCacheDuration;

                        if (withinSleepCache)
                        {
                            RenderCurrentIcon(displayedPercent, false, true);
                            statusItem.Text = string.Format("Сон / вне зоны · было {0}%", displayedPercent);
                            detailItem.Text = lastKnownMillivolts > 0
                                ? string.Format("Последнее напряжение: {0:0.00} В ({1} мВ)", lastKnownMillivolts / 1000.0, lastKnownMillivolts)
                                : "Ожидание связи с наушниками...";

                            string tip = string.Format("Razer Barracuda X — Сон, было {0}%", displayedPercent);
                            SetTooltip(tip);
                            LogState(string.Format("Сон / кэш: было {0}% ({1})", displayedPercent, status));
                        }
                        else
                        {
                            recentMillivolts.Clear();
                            lastKnownMillivolts = 0;
                            isChargingSticky = false;
                            notChargingStreak = 0;

                            RenderCurrentIcon(null, false, false);
                            string shortStatus = string.IsNullOrEmpty(status) ? "Нет связи" : status;
                            statusItem.Text = shortStatus;
                            detailItem.Text = "Напряжение: —";

                            SetTooltip("Razer Barracuda X: " + shortStatus);
                            LogState("Оффлайн: " + shortStatus);
                        }
                    }
                }));
            }

            bool EvaluateCharging(BatteryReading reading)
            {
                // Rely strictly on hardware charging indicators (voltage >= 4185 mV or PWM ripple >= 35 mV)
                // so charging the headset while powered off never locks the app into a false charging state.
                bool currentlyCharging = reading.Charging;

                if (currentlyCharging)
                {
                    isChargingSticky = true;
                    notChargingStreak = 0;
                    return true;
                }
                if (!isChargingSticky) return false;

                if (++notChargingStreak < NotChargingChecksToRelease)
                    return true;

                isChargingSticky = false;
                recentMillivolts.Clear();
                return false;
            }

            int SmoothMillivolts(int mv)
            {
                recentMillivolts.Add(mv);
                if (recentMillivolts.Count > 5)
                    recentMillivolts.RemoveAt(0);

                var sorted = new List<int>(recentMillivolts);
                sorted.Sort();
                return sorted[sorted.Count / 2];
            }

            static string GetLevelDescription(int percent)
            {
                if (percent >= 80) return "высокий";
                if (percent >= 50) return "хороший";
                if (percent > 20)  return "средний";
                return "низкий!";
            }

            void CheckBatteryAlerts(int percent)
            {
                if (percent >= 25)
                {
                    lastAlertLevel = -1;
                    return;
                }

                int level = percent <= 5 ? 5 : (percent <= 10 ? 10 : (percent <= 20 ? 20 : -1));
                if (level < 0) return;

                if (lastAlertLevel != -1 && level >= lastAlertLevel) return;

                lastAlertLevel = level;
                string title = "Razer Barracuda X";
                string body = level <= 5
                    ? string.Format("Критический заряд: {0}%", percent)
                    : string.Format("Низкий заряд: {0}%", percent);

                Color accent = level <= 5 ? Color.FromArgb(255, 59, 48) : Color.FromArgb(255, 204, 0);
                ShowNotification(title, body, accent, level <= 5 ? ToolTipIcon.Error : ToolTipIcon.Warning, true);
                LogState(string.Format("Отправлено уведомление о низком заряде (порог {0}%, текущий {1}%)", level, percent));
            }

            void ShowNotification(string title, string body, Color accentColor, ToolTipIcon iconType, bool isWarning)
            {
                try
                {
                    if (isWarning) SystemSounds.Exclamation.Play();
                    else SystemSounds.Asterisk.Play();
                }
                catch { }

                try
                {
                    trayIcon.ShowBalloonTip(4500, title, body, iconType);
                }
                catch { }

                try
                {
                    if (activeToast != null && !activeToast.IsDisposed)
                    {
                        activeToast.Close();
                        activeToast.Dispose();
                    }
                    activeToast = new ToastNotificationForm(title, body, accentColor);
                    activeToast.Show();
                }
                catch { }
            }

            void SetTooltip(string tip)
            {
                trayIcon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            }

            void RenderCurrentIcon(int? percent, bool charging, bool sleeping)
            {
                using (Bitmap bmp = iconStyle == IconStyle.ApplePillNumber
                    ? RenderAppleNumberPill(percent, charging, sleeping)
                    : RenderAppleClassicBar(percent, charging, sleeping))
                {
                    IntPtr hIcon = bmp.GetHicon();
                    Icon newIcon = Icon.FromHandle(hIcon);
                    Icon oldIcon = currentIcon;
                    IntPtr oldHIcon = currentHIcon;

                    currentIcon = newIcon;
                    currentHIcon = hIcon;
                    trayIcon.Icon = currentIcon;

                    if (oldIcon != null) oldIcon.Dispose();
                    if (oldHIcon != IntPtr.Zero) DestroyIcon(oldHIcon);
                }
            }

            /// <summary>
            /// Renders the Apple iOS Battery Pill with Percentage inside (matching the reference 1:1):
            /// - Wide 1.82:1 stadium capsule with smooth vector curves and separated D-shaped right terminal cap
            /// - Drawn on a 64x64 master canvas and supersampled to 32x32 so Windows 11 never upscales/pixelates it
            /// - 80..100% (or charging): Apple Green (#34C759) pill + white text (+ lightning bolt when charging)
            /// - 50..79%: Pure White (#FFFFFF) pill + dark charcoal text (#2C2C2E)
            /// - 21..49%: Apple Yellow (#FECC0B) pill + dark charcoal text (#2C2C2E)
            /// - 0..20%: Apple Gray (#949499) pill with Apple Red (#FF2D23) left cap + white text
            /// </summary>
            static Bitmap RenderAppleNumberPill(int? percent, bool charging, bool sleeping)
            {
                const int S = 64;
                const int TargetSize = 32;

                using (var master = new Bitmap(S, S, PixelFormat.Format32bppArgb))
                using (var g = Graphics.FromImage(master))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                    Color pillColor, textColor, nubColor;
                    Color? leftFillColor = null;
                    float leftFillRatio = 0f;

                    if (!percent.HasValue || sleeping)
                    {
                        pillColor = Color.FromArgb(142, 142, 147);
                        nubColor = pillColor;
                        textColor = Color.White;
                    }
                    else if (charging || percent.Value >= 80)
                    {
                        pillColor = Color.FromArgb(52, 199, 89); // Apple iOS Green #34C759
                        nubColor = pillColor;
                        textColor = Color.White;
                    }
                    else if (percent.Value >= 50)
                    {
                        pillColor = Color.FromArgb(255, 255, 255); // Pure White #FFFFFF
                        nubColor = pillColor;
                        textColor = Color.FromArgb(44, 44, 46);    // Apple Dark Charcoal #2C2C2E
                    }
                    else if (percent.Value > 20)
                    {
                        pillColor = Color.FromArgb(254, 204, 11);  // Apple iOS Yellow #FECC0B
                        nubColor = pillColor;
                        textColor = Color.FromArgb(44, 44, 46);    // Apple Dark Charcoal #2C2C2E
                    }
                    else
                    {
                        pillColor = Color.FromArgb(148, 148, 153); // Apple iOS Gray body
                        nubColor = pillColor;
                        textColor = Color.White;
                        leftFillColor = Color.FromArgb(255, 45, 35); // Apple iOS Red left bar
                        leftFillRatio = 0.21f;
                    }

                    // Wide 1.82:1 Apple iOS capsule (width = 54, height = 29.6, y = 17.2)
                    var pillRect = new RectangleF(1.0f, 17.2f, 54.0f, 29.6f);
                    const float radius = 10.0f;

                    using (var path = PillPath(pillRect, radius))
                    {
                        using (var b = new SolidBrush(pillColor))
                        {
                            g.FillPath(b, path);
                        }
                        if (leftFillColor.HasValue && leftFillRatio > 0f)
                        {
                            Region oldClip = g.Clip;
                            g.SetClip(path);
                            using (var lb = new SolidBrush(leftFillColor.Value))
                            {
                                g.FillRectangle(lb, pillRect.X, pillRect.Y, pillRect.Width * leftFillRatio, pillRect.Height);
                            }
                            g.Clip = oldClip;
                        }
                    }

                    // Separated D-shaped terminal cap on the right
                    using (var nubPath = new GraphicsPath())
                    {
                        nubPath.AddArc(57.8f - 4.8f, 26.5f, 9.6f, 11.0f, -90, 180);
                        nubPath.CloseFigure();
                        using (var nb = new SolidBrush(nubColor))
                        {
                            g.FillPath(nb, nubPath);
                        }
                    }

                    string label = percent.HasValue ? percent.Value.ToString() : "--";
                    float fontSize = charging
                        ? (label.Length >= 3 ? 17.5f : 21.0f)
                        : (label.Length >= 3 ? 21.0f : 24.5f);

                    using (var font = new Font("Segoe UI Semibold", fontSize, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var tb = new SolidBrush(textColor))
                    {
                        var fmt = StringFormat.GenericTypographic;
                        SizeF sz = g.MeasureString(label, font, PointF.Empty, fmt);

                        float boltSpace = charging ? 11.5f : 0f;
                        float totalContentW = sz.Width + boltSpace;
                        float offsetRight = leftFillColor.HasValue ? 2.5f : 0f;
                        float startX = pillRect.X + (pillRect.Width - totalContentW) / 2f + offsetRight;
                        float startY = pillRect.Y + (pillRect.Height - sz.Height) / 2f + 0.5f;

                        g.DrawString(label, font, tb, startX, startY, fmt);

                        if (charging)
                        {
                            float bx = startX + sz.Width + 2.0f;
                            float cy = pillRect.Y + pillRect.Height / 2f;
                            PointF[] bolt =
                            {
                                new PointF(bx + 6.5f, cy - 10.0f),
                                new PointF(bx + 0.0f, cy + 1.0f),
                                new PointF(bx + 4.5f, cy + 1.0f),
                                new PointF(bx + 2.5f, cy + 10.0f),
                                new PointF(bx + 9.5f, cy - 1.0f),
                                new PointF(bx + 5.0f, cy - 1.0f)
                            };
                            g.FillPolygon(tb, bolt);
                        }
                    }

                    var outBmp = new Bitmap(TargetSize, TargetSize, PixelFormat.Format32bppArgb);
                    using (var og = Graphics.FromImage(outBmp))
                    {
                        og.Clear(Color.Transparent);
                        og.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        og.SmoothingMode = SmoothingMode.HighQuality;
                        og.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        og.DrawImage(master, new Rectangle(0, 0, TargetSize, TargetSize));
                    }
                    return outBmp;
                }
            }

            /// <summary>
            /// Renders the top-row Apple macOS/iOS Classic Battery Bar icon at native 16x16 tray resolution.
            /// </summary>
            static Bitmap RenderAppleClassicBar(int? percent, bool charging, bool sleeping)
            {
                var bmp = new Bitmap(16, 16, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                    Color frameColor = Color.FromArgb(152, 152, 157);
                    var outerRect = new RectangleF(0.5f, 3.5f, 12.2f, 9f);
                    using (var path = PillPath(outerRect, 2.2f))
                    {
                        using (var innerBg = new SolidBrush(Color.FromArgb(28, 28, 30)))
                            g.FillPath(innerBg, path);
                        using (var pen = new Pen(frameColor, 1.1f))
                            g.DrawPath(pen, path);
                    }

                    using (var nb = new SolidBrush(frameColor))
                    {
                        g.FillPie(nb, 13.2f, 6.2f, 2.5f, 3.6f, -90, 180);
                    }

                    if (percent.HasValue)
                    {
                        Color fillColor;
                        if (sleeping) fillColor = Color.FromArgb(120, 120, 128);
                        else if (charging || percent.Value >= 80) fillColor = Color.FromArgb(52, 199, 89);
                        else if (percent.Value > 20) fillColor = Color.FromArgb(255, 204, 0);
                        else fillColor = Color.FromArgb(255, 59, 48);

                        float maxFillW = 9.2f;
                        float fillW = Math.Max(2.0f, maxFillW * (Math.Min(100, percent.Value) / 100f));
                        var fillRect = new RectangleF(2.0f, 5.0f, fillW, 6.0f);
                        using (var fillPath = PillPath(fillRect, 1.2f))
                        using (var fb = new SolidBrush(fillColor))
                        {
                            g.FillPath(fb, fillPath);
                        }

                        if (charging)
                        {
                            PointF[] bolt =
                            {
                                new PointF(8.0f, 1.8f),
                                new PointF(4.2f, 8.2f),
                                new PointF(6.8f, 8.2f),
                                new PointF(5.5f, 14.2f),
                                new PointF(9.5f, 7.6f),
                                new PointF(6.9f, 7.6f)
                            };
                            using (var outlinePen = new Pen(Color.FromArgb(28, 28, 30), 2.0f) { LineJoin = LineJoin.Round })
                                g.DrawPolygon(outlinePen, bolt);
                            using (var wb = new SolidBrush(Color.White))
                                g.FillPolygon(wb, bolt);
                        }
                    }
                }
                return bmp;
            }

            static void DrawAppleSfDigits(Bitmap bmp, string text, Color fg)
            {
                bool compact = text.Length >= 3;
                var table = compact ? GlyphsCompact : Glyphs4x7;
                int gap = 1;
                int totalW = 0;

                foreach (char c in text)
                {
                    string[] rows;
                    if (!table.TryGetValue(c, out rows) && !Glyphs4x7.TryGetValue(c, out rows)) continue;
                    totalW += rows[0].Length;
                }
                totalW += Math.Max(0, text.Length - 1) * gap;

                // Center inside the 13px pill body (x = 0..12), y = 4..10 (7px tall inside y = 2..12)
                int curX = (13 - totalW) / 2;
                int startY = 4;

                foreach (char c in text)
                {
                    string[] rows;
                    if (!table.TryGetValue(c, out rows) && !Glyphs4x7.TryGetValue(c, out rows)) continue;
                    int gw = rows[0].Length;

                    for (int r = 0; r < 7; r++)
                    {
                        for (int col = 0; col < gw; col++)
                        {
                            char ch = rows[r][col];
                            if (ch == '.') continue;
                            int px = curX + col;
                            int py = startY + r;
                            if (px < 0 || px >= bmp.Width || py < 0 || py >= bmp.Height) continue;

                            if (ch == '#')
                            {
                                bmp.SetPixel(px, py, fg);
                            }
                            else if (ch == '+')
                            {
                                Color bg = bmp.GetPixel(px, py);
                                const int a = 150;
                                int rr = (fg.R * a + bg.R * (255 - a)) / 255;
                                int gg = (fg.G * a + bg.G * (255 - a)) / 255;
                                int bb = (fg.B * a + bg.B * (255 - a)) / 255;
                                bmp.SetPixel(px, py, Color.FromArgb(bg.A, rr, gg, bb));
                            }
                        }
                    }
                    curX += gw + gap;
                }
            }

            static GraphicsPath PillPath(RectangleF bounds, float radius)
            {
                float d = Math.Max(1f, radius * 2f);
                var path = new GraphicsPath();
                path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
                path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
                path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
                path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                return path;
            }

            static string StateFilePath
            {
                get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "last_percent.txt"); }
            }

            static void LoadState(out int percent, out IconStyle style)
            {
                percent = -1;
                style = IconStyle.ApplePillNumber;
                try
                {
                    if (File.Exists(StateFilePath))
                    {
                        string[] parts = File.ReadAllText(StateFilePath).Trim().Split(';');
                        int p;
                        if (parts.Length >= 1 && int.TryParse(parts[0], out p) && p >= 0 && p <= 100)
                            percent = p;
                        int s;
                        if (parts.Length >= 2 && int.TryParse(parts[1], out s) && (s == 0 || s == 1))
                            style = (IconStyle)s;
                    }
                }
                catch { }
            }

            static void SaveState(int percent, IconStyle style)
            {
                try
                {
                    File.WriteAllText(StateFilePath, string.Format("{0};{1}", percent, (int)style));
                }
                catch { }
            }

            void LogState(string summary)
            {
                if (summary == lastLoggedSummary) return;
                lastLoggedSummary = summary;

                try
                {
                    string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tray.log");
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > MaxLogBytes)
                    {
                        string[] lines = File.ReadAllLines(path);
                        int skip = Math.Max(0, lines.Length - KeepLogLines);
                        File.WriteAllLines(path, lines.Skip(skip).ToArray());
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + summary + Environment.NewLine);
                }
                catch { }
            }

            bool IsAutostartEnabled()
            {
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegKey, false))
                    {
                        if (key == null) return false;
                        string val = key.GetValue(AppName) as string;
                        if (string.IsNullOrEmpty(val)) return false;
                        string expected = "\"" + Application.ExecutablePath + "\"";
                        return string.Equals(val.Trim(), expected, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(val.Trim().Trim('"'), Application.ExecutablePath, StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch { return false; }
            }

            void ToggleAutostart(object sender, EventArgs e)
            {
                bool enable = !IsAutostartEnabled();
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunRegKey))
                    {
                        if (key != null)
                        {
                            if (enable)
                                key.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
                            else
                                key.DeleteValue(AppName, false);
                        }
                    }
                }
                catch { }
                autostartItem.Checked = IsAutostartEnabled();
            }

            void ExitApp()
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                pollTimer.Stop();
                if (activeToast != null && !activeToast.IsDisposed)
                {
                    activeToast.Close();
                    activeToast.Dispose();
                }
                trayIcon.Visible = false;
                if (currentIcon != null) currentIcon.Dispose();
                if (currentHIcon != IntPtr.Zero) DestroyIcon(currentHIcon);
                trayIcon.Dispose();
                uiInvoker.Dispose();
                Application.Exit();
            }
        }

        sealed class ToastNotificationForm : Form
        {
            readonly string titleText;
            readonly string bodyText;
            readonly Color accentColor;
            readonly System.Windows.Forms.Timer closeTimer;

            protected override bool ShowWithoutActivation
            {
                get { return true; }
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    const int WS_EX_TOPMOST = 0x00000008;
                    const int WS_EX_TOOLWINDOW = 0x00000080;
                    const int WS_EX_NOACTIVATE = 0x08000000;
                    CreateParams cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                    return cp;
                }
            }

            public ToastNotificationForm(string title, string body, Color accent)
            {
                titleText = title;
                bodyText = body;
                accentColor = accent;

                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                ShowInTaskbar = false;
                TopMost = true;
                DoubleBuffered = true;
                BackColor = Color.FromArgb(28, 32, 38);
                Size = new Size(235, 62);

                Rectangle workArea = Screen.PrimaryScreen.WorkingArea;
                Location = new Point(workArea.Right - Width - 16, workArea.Bottom - Height - 16);

                Click += (s, e) => Close();

                closeTimer = new System.Windows.Forms.Timer { Interval = 4500 };
                closeTimer.Tick += (s, e) =>
                {
                    closeTimer.Stop();
                    Close();
                };
                closeTimer.Start();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;

                using (var accentBrush = new SolidBrush(accentColor))
                {
                    g.FillRectangle(accentBrush, 0, 0, 4, Height);
                }

                using (var borderPen = new Pen(Color.FromArgb(65, 75, 90), 1))
                {
                    g.DrawRectangle(borderPen, 0, 0, Width - 1, Height - 1);
                }

                using (var titleFont = new Font("Segoe UI", 9.5f, FontStyle.Bold, GraphicsUnit.Point))
                using (var bodyFont = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point))
                {
                    TextRenderer.DrawText(
                        g,
                        titleText,
                        titleFont,
                        new Rectangle(14, 10, Width - 22, 20),
                        Color.FromArgb(248, 250, 252),
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding
                    );

                    TextRenderer.DrawText(
                        g,
                        bodyText,
                        bodyFont,
                        new Rectangle(14, 32, Width - 22, 20),
                        Color.FromArgb(203, 213, 225),
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding
                    );
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && closeTimer != null)
                {
                    closeTimer.Stop();
                    closeTimer.Dispose();
                }
                base.Dispose(disposing);
            }
        }
    }
}
