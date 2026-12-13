using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Bssist.Models;
using Bssist.Services;

namespace Bssist;

public sealed class MainForm : Form
{
    private readonly string[] _startupArgs;

    // DPI Scaling State (96 DPI = 1.0x, 144 DPI = 1.5x, 192 DPI = 2.0x)
    private float _dpiScale = 1.0f;
    private int S(float dip) => (int)Math.Round(dip * _dpiScale);
    private float Sf(float dip) => dip * _dpiScale;

    // Auth & Resolved Video State
    private string _sessdata = "";
    private BiliAccountInfo? _accountInfo;
    private BiliVideoInfo? _resolvedVideo;
    private Image? _coverImage;
    private List<BiliQualityOption> _qualities = [];
    private BiliQualityOption? _selectedQuality;
    private readonly HashSet<long> _selectedCids = [];
    private bool _isResolving;
    private string? _errorMessage;

    // Modal & Popover State
    private bool _showAuthModal;
    private bool _showManualCookieMode;
    private Bitmap? _qrBitmap;
    private string _qrStatusText = "请使用哔哩哔哩客户端扫码登录";
    private CancellationTokenSource? _qrPollCts;
    private bool _showEasterEgg;

    // Queue Scroll & Hit Testing
    private int _queueScrollOffset;
    private int _maxQueueScroll;
    private Point _mousePos = new(-1, -1);
    private bool _mouseDown;
    private string? _hoveredHitKey;
    private readonly List<HitRegion> _hitRegions = [];
    private readonly List<(Rectangle Bounds, DownloadTaskItem Item)> _taskRowDoubleClickRegions = [];
    private readonly ToolTip _toolTip = new() { InitialDelay = 350, ReshowDelay = 150, ShowAlways = true };
    private string? _lastHoveredTooltip;
    private long _lastProgressPaintTicks;
    private readonly System.Windows.Forms.Timer _throttledRepaintTimer = new() { Interval = 70 };

    // Native Win32 EDIT Controls (100% crash-free in CrossOver / Wine & Windows)
    private readonly TextBox _urlInputBox;
    private readonly Panel _urlHostPanel;
    private readonly TextBox _cookieInputBox;
    private readonly Panel _cookieHostPanel;

    // Verified CJK Font Family (pixel-tested to guarantee zero tofu boxes in Wine/CrossOver & Windows)
    private readonly PrivateFontCollection _privateFonts = new();
    private readonly FontFamily _uiFontFamily;
    private Font _fontTitle = null!;
    private Font _fontBody = null!;
    private Font _fontBodyMedium = null!;
    private Font _fontSmall = null!;
    private Font _fontBadge = null!;
    private Font _fontInput = null!;

    private enum VectorIconKind
    {
        None,
        DownloadArrow,
        Lock,
        Close,
        Pause,
        Play,
        Retry
    }

    private sealed record HitRegion(Rectangle Bounds, string Key, Action OnClick, string? Tooltip = null);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int AddFontResourceExW(string lpszFilename, uint fl, IntPtr pdv);

    public MainForm(string[] args)
    {
        _startupArgs = args;
        AutoScaleMode = AutoScaleMode.None;

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint,
            true);
        DoubleBuffered = true;

        Text = "Bssist";
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(18, 18, 20);
        ForeColor = Color.FromArgb(245, 245, 247);

        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "AppIcon.ico");
            if (File.Exists(icoPath))
                Icon = new Icon(icoPath);
            else if (Environment.ProcessPath is { } procPath && File.Exists(procPath))
                Icon = Icon.ExtractAssociatedIcon(procPath);
        }
        catch { }

        _uiFontFamily = PickVerifiedChineseFontFamily(_privateFonts);

        // Native Win32 EDIT control for URL input (only shown when focused or non-empty so placeholder draws in crisp GDI+!)
        _urlHostPanel = new Panel
        {
            BackColor = Color.FromArgb(28, 28, 33),
            Cursor = Cursors.IBeam,
            Visible = false
        };
        _urlInputBox = new TextBox
        {
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(28, 28, 33),
            ForeColor = Color.FromArgb(245, 245, 247),
            ImeMode = ImeMode.Disable,
            ShortcutsEnabled = true
        };
        _urlHostPanel.Click += (_, _) => FocusUrlInput();

        _urlInputBox.TextChanged += (_, _) =>
        {
            SyncInputVisibility();
            Invalidate();
        };
        _urlInputBox.GotFocus += (_, _) =>
        {
            SyncInputVisibility();
            Invalidate();
        };
        _urlInputBox.LostFocus += (_, _) =>
        {
            SyncInputVisibility();
            Invalidate();
        };
        _urlInputBox.KeyDown += UrlInputBox_KeyDown;

        _urlHostPanel.Controls.Add(_urlInputBox);
        Controls.Add(_urlHostPanel);

        // Native Win32 EDIT control for Manual SESSDATA Cookie modal
        _cookieHostPanel = new Panel
        {
            BackColor = Color.FromArgb(34, 34, 40),
            Visible = false,
            Cursor = Cursors.IBeam
        };
        _cookieInputBox = new TextBox
        {
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(34, 34, 40),
            ForeColor = Color.FromArgb(245, 245, 247),
            ImeMode = ImeMode.Disable,
            ShortcutsEnabled = true
        };
        _cookieHostPanel.Click += (_, _) => _cookieInputBox.Focus();
        _cookieInputBox.KeyDown += CookieInputBox_KeyDown;
        _cookieHostPanel.Controls.Add(_cookieInputBox);
        Controls.Add(_cookieHostPanel);

        _throttledRepaintTimer.Tick += (_, _) =>
        {
            _throttledRepaintTimer.Stop();
            _lastProgressPaintTicks = Stopwatch.GetTimestamp();
            if (!IsDisposed) Invalidate();
        };

        ApplyDpiMetrics(DeviceDpi > 0 ? DeviceDpi : 96, resizeWindow: true);
        SyncInputVisibility();

        _sessdata = DownloadManager.LoadConfig("BiliSessdata") ?? "";
        _cookieInputBox.Text = _sessdata;

        DownloadManager.Shared.Tasks.CollectionChanged += OnTasksCollectionChanged;
        DownloadManager.Shared.PropertyChanged += OnDownloadManagerPropertyChanged;

        foreach (var existing in DownloadManager.Shared.Tasks)
            existing.PropertyChanged += OnTaskItemPropertyChanged;

        Load += OnFormLoad;
    }

    private void FocusUrlInput()
    {
        if (_showAuthModal) return;
        _urlHostPanel.Visible = true;
        _urlHostPanel.BringToFront();
        _urlInputBox.Focus();
        Invalidate();
    }

    private void SyncInputVisibility()
    {
        if (_showAuthModal)
        {
            _urlHostPanel.Visible = false;
            return;
        }
        bool shouldShowNativeEdit = _urlInputBox.Focused || !string.IsNullOrEmpty(_urlInputBox.Text);
        _urlHostPanel.Visible = shouldShowNativeEdit;
    }

    /// <summary>
    /// Pixel-verifies candidate fonts by actually rendering Chinese glyphs ("哔哩哔哩高清下载") onto an offscreen Bitmap
    /// and measuring real ink bounds + glyph width. Eliminates Wine/CrossOver PingFang CFF2 tofu-box bugs completely!
    /// </summary>
    private static FontFamily PickVerifiedChineseFontFamily(PrivateFontCollection privateFonts)
    {
        // In Wine / CrossOver on macOS, load true outline CJK fonts directly first if available
        if (WineCompat.IsRunningUnderWine)
        {
            string[] macFontFiles =
            [
                @"Z:\System\Library\Fonts\Hiragino Sans GB.ttc",
                @"Z:\System\Library\Fonts\STHeiti Medium.ttc",
                @"Z:\System\Library\Fonts\Supplemental\Arial Unicode.ttf",
                @"Z:\Library\Fonts\Arial Unicode.ttf"
            ];
            foreach (string path in macFontFiles)
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    _ = AddFontResourceExW(path, 0x10 /* FR_PRIVATE */, IntPtr.Zero);
                    privateFonts.AddFontFile(path);
                    foreach (var fam in privateFonts.Families)
                    {
                        if (VerifyFontRendersChinese(fam))
                            return fam;
                    }
                }
                catch { }
            }
        }

        string[] candidates =
        [
            "Microsoft YaHei UI",
            "Microsoft YaHei",
            "Hiragino Sans GB",
            "Arial Unicode MS",
            "STHeiti",
            "Heiti SC",
            "SimHei",
            "SimSun",
            "Songti SC",
            "NSimSun",
            "Segoe UI"
        ];

        try
        {
            using var installed = new InstalledFontCollection();
            var byName = installed.Families.ToDictionary(f => f.Name, f => f, StringComparer.OrdinalIgnoreCase);

            foreach (string name in candidates)
            {
                if (byName.TryGetValue(name, out var fam) && VerifyFontRendersChinese(fam))
                    return fam;
            }

            // Scan any other installed font that passes Chinese ink verification
            foreach (var fam in installed.Families)
            {
                if (VerifyFontRendersChinese(fam))
                    return fam;
            }
        }
        catch { }

        return FontFamily.GenericSansSerif;
    }

    private static bool VerifyFontRendersChinese(FontFamily family)
    {
        try
        {
            FontStyle style = family.IsStyleAvailable(FontStyle.Regular) ? FontStyle.Regular
                : (family.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Italic);
            using var testFont = new Font(family, 18f, style, GraphicsUnit.Pixel, 134);
            using var bmp = new Bitmap(220, 36, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Black);
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                // Compare two distinct Chinese strings: tofu boxes produce identical pixel patterns and narrow widths!
                g.DrawString("哔哩高清视频", testFont, Brushes.White, new PointF(2, 4));
            }

            int minX = 220, maxX = 0, litPixels = 0;
            for (int y = 0; y < bmp.Height; y++)
            {
                for (int x = 0; x < bmp.Width; x++)
                {
                    if (bmp.GetPixel(x, y).R > 40)
                    {
                        litPixels++;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                    }
                }
            }

            int span = maxX - minX;
            // 6 full-width Chinese chars at 18px MUST span at least 88px (6 tofu boxes only span ~36-48px!)
            if (span < 88 || litPixels < 180) return false;

            // Also verify two different Chinese chars don't produce identical bitmaps (tofu box detector)
            using var bmpA = new Bitmap(28, 28, PixelFormat.Format32bppArgb);
            using var bmpB = new Bitmap(28, 28, PixelFormat.Format32bppArgb);
            using (var ga = Graphics.FromImage(bmpA))
            {
                ga.Clear(Color.Black);
                ga.DrawString("国", testFont, Brushes.White, new PointF(2, 2));
            }
            using (var gb = Graphics.FromImage(bmpB))
            {
                gb.Clear(Color.Black);
                gb.DrawString("一", testFont, Brushes.White, new PointF(2, 2));
            }
            int diff = 0;
            for (int y = 0; y < 28; y++)
                for (int x = 0; x < 28; x++)
                    if (Math.Abs(bmpA.GetPixel(x, y).R - bmpB.GetPixel(x, y).R) > 30) diff++;

            return diff > 25;
        }
        catch
        {
            return false;
        }
    }

    private Font CreateUiFont(float pixelSize, bool bold)
    {
        FontStyle desired = bold ? FontStyle.Bold : FontStyle.Regular;
        if (!_uiFontFamily.IsStyleAvailable(desired))
        {
            desired = _uiFontFamily.IsStyleAvailable(FontStyle.Regular) ? FontStyle.Regular : FontStyle.Bold;
        }
        return new Font(_uiFontFamily, pixelSize, desired, GraphicsUnit.Pixel, 134);
    }

    private void ApplyDpiMetrics(int dpi, bool resizeWindow)
    {
        float newScale = Math.Clamp(dpi / 96f, 1.0f, 3.5f);
        _dpiScale = newScale;

        _fontTitle?.Dispose();
        _fontBody?.Dispose();
        _fontBodyMedium?.Dispose();
        _fontSmall?.Dispose();
        _fontBadge?.Dispose();
        _fontInput?.Dispose();

        _fontTitle = CreateUiFont(Sf(15.5f), bold: true);
        _fontBody = CreateUiFont(Sf(13.0f), bold: false);
        _fontBodyMedium = CreateUiFont(Sf(13.0f), bold: true);
        _fontSmall = CreateUiFont(Sf(12.0f), bold: false);
        _fontBadge = CreateUiFont(Sf(10.8f), bold: true);
        _fontInput = CreateUiFont(Sf(13.0f), bold: false);

        _urlInputBox.Font = _fontInput;
        _cookieInputBox.Font = _fontSmall;

        MinimumSize = new Size(S(560), S(560));
        if (resizeWindow)
        {
            ClientSize = new Size(S(620), S(640));
        }

        LayoutNativeInputs();
        Invalidate();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplyDpiMetrics(e.DeviceDpiNew, resizeWindow: true);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        WineCompat.RegisterUiContext(SynchronizationContext.Current);
        if (DeviceDpi > 0 && Math.Abs(DeviceDpi / 96f - _dpiScale) > 0.02f)
        {
            ApplyDpiMetrics(DeviceDpi, resizeWindow: true);
        }

        if (!WineCompat.IsRunningUnderWine)
        {
            try
            {
                int darkMode = 1;
                _ = DwmSetWindowAttribute(Handle, 20, ref darkMode, sizeof(int));
            }
            catch { }
        }
    }

    private async void OnFormLoad(object? sender, EventArgs e)
    {
        WineCompat.RegisterUiContext(SynchronizationContext.Current);
        if (DeviceDpi > 0 && Math.Abs(DeviceDpi / 96f - _dpiScale) > 0.02f)
        {
            ApplyDpiMetrics(DeviceDpi, resizeWindow: true);
        }
        LayoutNativeInputs();

        if (_startupArgs.Length >= 2 && _startupArgs[0] == "--self-test-ui")
        {
            await RunAutomatedUiSelfTestAsync(_startupArgs[1]);
            Close();
            return;
        }

        BiliAPIService.Shared.Prewarm(_sessdata);
        await RefreshAccountStatusAsync();
        TryInspectClipboardOnStartup();
    }

    private void SaveRenderedScreenshot(string path)
    {
        LayoutNativeInputs();
        using var bmp = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            OnPaint(new PaintEventArgs(g, ClientRectangle));
            if (_urlHostPanel.Visible)
            {
                using var bg = new SolidBrush(_urlHostPanel.BackColor);
                g.FillRectangle(bg, _urlHostPanel.Bounds);
                DrawUiText(g, _urlInputBox.Text, _fontInput, _urlHostPanel.Bounds, _urlInputBox.ForeColor, StringAlignment.Near);
            }
        }
        bmp.Save(path, ImageFormat.Png);
    }

    private async Task RunAutomatedUiSelfTestAsync(string logPath)
    {
        var sb = new System.Text.StringBuilder();
        string outDir = Path.GetDirectoryName(logPath) ?? ".";
        sb.AppendLine($"IsWine={WineCompat.IsRunningUnderWine} DeviceDpi={DeviceDpi} Scale={_dpiScale:F2} Font={_uiFontFamily.Name}");
        try
        {
            SaveRenderedScreenshot(Path.Combine(outDir, "shot_empty.png"));

            FocusUrlInput();
            Application.DoEvents();
            _urlInputBox.Text = "https://www.bilibili.com/video/BV1wv1WziEtR";
            SyncInputVisibility();
            Application.DoEvents();
            await ResolveInputAsync();
            await Task.Delay(500);

            if (_resolvedVideo is not null && _selectedQuality is not null)
            {
                var demoTask = new DownloadTaskItem(
                    _resolvedVideo.Bvid,
                    _resolvedVideo.Pages[0].Cid,
                    _resolvedVideo.Title,
                    null,
                    _resolvedVideo.CoverUrl,
                    _selectedQuality,
                    DownloadManager.Shared.DownloadDirectory,
                    VideoPlatform.Bilibili);
                demoTask.State = TaskStateKind.Downloading;
                demoTask.UpdateProgress(0.64, 24.8 * 1024 * 1024, 54 * 1024 * 1024, 84 * 1024 * 1024);
                DownloadManager.Shared.Tasks.Add(demoTask);
            }
            _showEasterEgg = true;
            SaveRenderedScreenshot(Path.Combine(outDir, "shot_resolved.png"));
            _showEasterEgg = false;

            var qr = await BiliAPIService.Shared.GenerateQrCodeAsync();
            _qrBitmap = QrCodeGenerator.CreateQrBitmap(qr.Url, S(220));
            _showAuthModal = true;
            SyncInputVisibility();
            SaveRenderedScreenshot(Path.Combine(outDir, "shot_qrmodal.png"));

            sb.AppendLine($"[ALL_OK] Title={_resolvedVideo?.Title} Cid={_resolvedVideo?.Pages.FirstOrDefault()?.Cid} Qualities={string.Join(",", _qualities.Select(q => q.Label))}");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"[FAIL] {ex}");
        }
        File.WriteAllText(logPath, sb.ToString());
    }

    private void OnTasksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
        {
            foreach (DownloadTaskItem item in e.NewItems)
                item.PropertyChanged += OnTaskItemPropertyChanged;
        }
        if (e.OldItems is not null)
        {
            foreach (DownloadTaskItem item in e.OldItems)
                item.PropertyChanged -= OnTaskItemPropertyChanged;
        }
        SafeInvalidate();
    }

    private void OnDownloadManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadManager.TotalSpeedBps))
            SafeInvalidateThrottled();
        else
            SafeInvalidateImmediate();
    }

    private void OnTaskItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DownloadTaskItem.State) or nameof(DownloadTaskItem.OutputFilePath) or nameof(DownloadTaskItem.ErrorMessage))
            SafeInvalidateImmediate();
        else
            SafeInvalidateThrottled();
    }

    private void SafeInvalidateImmediate()
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(new Action(SafeInvalidateImmediate));
            return;
        }
        _throttledRepaintTimer.Stop();
        _lastProgressPaintTicks = Stopwatch.GetTimestamp();
        Invalidate();
    }

    private void SafeInvalidateThrottled()
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(new Action(SafeInvalidateThrottled));
            return;
        }
        long now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_lastProgressPaintTicks, now).TotalMilliseconds >= 65)
        {
            _throttledRepaintTimer.Stop();
            _lastProgressPaintTicks = now;
            Invalidate();
        }
        else if (!_throttledRepaintTimer.Enabled)
        {
            _throttledRepaintTimer.Start();
        }
    }

    private void SafeInvalidate() => SafeInvalidateImmediate();

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutNativeInputs();
        Invalidate();
    }

    private int GetHeaderCardHeight() => string.IsNullOrWhiteSpace(_sessdata) ? S(104) : S(64);

    private (Rectangle ClearRect, Rectangle PasteRect, Rectangle ResolveRect, int LeftmostX) ComputeInputButtonsLayout(Rectangle inputCardRect)
    {
        int btnH = S(30);
        int btnY = inputCardRect.Y + (S(50) - btnH) / 2;
        int rightX = inputCardRect.Right - S(12);

        int resolveW = S(64);
        var resolveRect = new Rectangle(rightX - resolveW, btnY, resolveW, btnH);
        rightX = resolveRect.Left - S(8);

        int pasteW = S(60);
        var pasteRect = new Rectangle(rightX - pasteW, btnY, pasteW, btnH);
        rightX = pasteRect.Left - S(8);

        Rectangle clearRect = Rectangle.Empty;
        if (!string.IsNullOrEmpty(_urlInputBox.Text))
        {
            int clearW = S(30);
            clearRect = new Rectangle(rightX - clearW, btnY, clearW, btnH);
            rightX = clearRect.Left - S(8);
        }

        return (clearRect, pasteRect, resolveRect, rightX);
    }

    private Rectangle ComputeUrlWellRect(Rectangle inputCardRect, int leftmostBtnX)
    {
        int wellX = inputCardRect.X + S(36);
        int wellW = Math.Max(S(110), leftmostBtnX - wellX - S(4));
        int wellH = S(34);
        int wellY = inputCardRect.Y + (S(50) - wellH) / 2;
        return new Rectangle(wellX, wellY, wellW, wellH);
    }

    private void LayoutNativeInputs()
    {
        if (_urlHostPanel is null || _urlInputBox is null) return;

        int marginX = S(18);
        int cardW = Math.Max(S(320), ClientSize.Width - marginX * 2);
        int headerY = S(16);
        int headerH = GetHeaderCardHeight();
        int inputCardY = headerY + headerH + S(14);
        var inputCardRect = new Rectangle(marginX, inputCardY, cardW, S(50));

        var (_, _, _, leftmostBtnX) = ComputeInputButtonsLayout(inputCardRect);
        var wellRect = ComputeUrlWellRect(inputCardRect, leftmostBtnX);

        _urlHostPanel.Location = new Point(wellRect.X + S(8), wellRect.Y + S(2));
        _urlHostPanel.Size = new Size(Math.Max(S(60), wellRect.Width - S(16)), wellRect.Height - S(4));

        int boxH = _urlInputBox.PreferredHeight;
        int boxY = Math.Max(0, (_urlHostPanel.Height - boxH) / 2);
        _urlInputBox.Location = new Point(0, boxY);
        _urlInputBox.Width = _urlHostPanel.Width;
        SyncInputVisibility();

        if (_showAuthModal && _showManualCookieMode && _accountInfo is null)
        {
            int modalW = S(304);
            int modalH = S(190);
            int modalX = (ClientSize.Width - modalW) / 2;
            int modalY = (ClientSize.Height - modalH) / 2;
            int cHostH = S(32);
            _cookieHostPanel.Location = new Point(modalX + S(24), modalY + S(62));
            _cookieHostPanel.Size = new Size(modalW - S(48), cHostH);

            int cBoxH = _cookieInputBox.PreferredHeight;
            _cookieInputBox.Location = new Point(S(4), Math.Max(0, (cHostH - cBoxH) / 2));
            _cookieInputBox.Width = modalW - S(56);
            _cookieHostPanel.Visible = true;
            _cookieHostPanel.BringToFront();
        }
        else
        {
            _cookieHostPanel.Visible = false;
        }
    }

    #region Pure GDI+ Text & Vector Icon Primitives

    private static void DrawUiText(
        Graphics g,
        string text,
        Font font,
        Rectangle bounds,
        Color color,
        StringAlignment align = StringAlignment.Near,
        StringAlignment lineAlign = StringAlignment.Center,
        bool wordWrap = false)
    {
        if (string.IsNullOrEmpty(text) || bounds.Width <= 2 || bounds.Height <= 2) return;
        using var brush = new SolidBrush(color);
        using var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = align,
            LineAlignment = lineAlign,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = wordWrap ? (StringFormatFlags)0 : StringFormatFlags.NoWrap
        };
        g.DrawString(text, font, brush, new RectangleF(bounds.X, bounds.Y, bounds.Width, bounds.Height), sf);
    }

    private static int MeasureUiTextWidth(Graphics g, string text, Font font)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        using var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
        };
        SizeF sz = g.MeasureString(text, font, 10000, sf);
        return (int)Math.Ceiling(sz.Width);
    }

    private int MeasurePillWidth(Graphics g, string text, Font font, int extraPadding, bool hasLeadingIcon = false)
    {
        int iconSpace = hasLeadingIcon ? S(15) : 0;
        return MeasureUiTextWidth(g, text, font) + extraPadding + iconSpace;
    }

    #endregion

    #region Custom Double-Buffered Liquid Glass GDI+ Rendering

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.InterpolationMode = InterpolationMode.Bilinear;

        _hitRegions.Clear();
        _taskRowDoubleClickRegions.Clear();
        LayoutNativeInputs();

        int w = ClientSize.Width;
        int h = ClientSize.Height;
        int marginX = S(18);
        int cardW = Math.Max(S(320), w - marginX * 2);

        using (var bgBrush = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(1, w), Math.Max(1, h)),
                   Color.FromArgb(20, 20, 23), Color.FromArgb(14, 14, 16), LinearGradientMode.Vertical))
        {
            g.FillRectangle(bgBrush, ClientRectangle);
        }

        // 1. Header Status & Control Card (Liquid Glass)
        int curY = S(16);
        int headerH = GetHeaderCardHeight();
        var headerRect = new Rectangle(marginX, curY, cardW, headerH);
        DrawLiquidGlassCard(g, headerRect, Sf(15f));
        DrawHeaderCardContents(g, headerRect);
        curY += headerH + S(14);

        // 2. URL Input & Stream Node Card (Liquid Glass)
        int inputCardH = MeasureInputCardHeight(g, cardW);
        var inputRect = new Rectangle(marginX, curY, cardW, inputCardH);
        DrawLiquidGlassCard(g, inputRect, Sf(15f));
        DrawInputCardContents(g, inputRect);
        curY += inputCardH + S(14);

        // 3. Task Queue Card (Liquid Glass)
        int bottomBarH = S(30);
        int queueH = Math.Max(S(110), h - curY - bottomBarH - S(18));
        var queueRect = new Rectangle(marginX, curY, cardW, queueH);
        DrawLiquidGlassCard(g, queueRect, Sf(15f));
        DrawQueueCardContents(g, queueRect);
        curY += queueH + S(10);

        // 4. Bottom Status Bar + Easter Egg Dot
        var bottomRect = new Rectangle(marginX + S(2), curY, cardW - S(4), bottomBarH);
        DrawBottomStatusBar(g, bottomRect);

        // 5. Floating Easter Egg Card
        if (_showEasterEgg)
        {
            DrawEasterEggFloatingCard(g, bottomRect);
        }

        // 6. Auth QR / Cookie Overlay Modal
        if (_showAuthModal)
        {
            _hitRegions.Clear();
            DrawAuthModalOverlay(g, ClientRectangle);
        }
    }

    private void DrawHeaderCardContents(Graphics g, Rectangle rect)
    {
        int badgeSz = S(38);
        var badgeRect = new Rectangle(rect.X + S(14), rect.Y + S(13), badgeSz, badgeSz);
        using (var path = CreateRoundedRectPath(badgeRect, Sf(10f)))
        using (var fill = new SolidBrush(Color.FromArgb(242, 255, 255, 255)))
        {
            g.FillPath(fill, path);
        }
        int tvInset = S(8);
        DrawLittleTvIcon(g, new Rectangle(badgeRect.X + tvInset, badgeRect.Y + tvInset, badgeSz - tvInset * 2, badgeSz - tvInset * 2),
            Color.FromArgb(17, 17, 20), Sf(2.0f));

        var dm = DownloadManager.Shared;
        int active = dm.ActiveCount;
        int paused = dm.PausedCount;
        double speed = dm.TotalSpeedBps;

        // Right-side global buttons
        int btnH = S(30);
        int btnY = rect.Y + S(17);
        int rightX = rect.Right - S(14);

        string authLabel = _accountInfo is not null
            ? (_accountInfo.IsVip ? $"{Truncate(_accountInfo.Uname, 8)} · 大会员" : Truncate(_accountInfo.Uname, 10))
            : (!string.IsNullOrWhiteSpace(_sessdata) ? "已配置凭据" : "账号");
        int authBtnW = Math.Max(S(62), MeasurePillWidth(g, authLabel, _fontSmall, S(26)));
        rightX -= authBtnW;
        var authBtnRect = new Rectangle(rightX, btnY, authBtnW, btnH);
        DrawGlassPillButton(g, authBtnRect, authLabel, _fontSmall, false);
        _hitRegions.Add(new HitRegion(authBtnRect, "header-auth", OpenAuthModal, "管理哔哩哔哩账号登录状态"));

        int folderBtnW = Math.Max(S(60), MeasurePillWidth(g, "目录", _fontSmall, S(26)));
        rightX -= S(8) + folderBtnW;
        var folderBtnRect = new Rectangle(rightX, btnY, folderBtnW, btnH);
        DrawGlassPillButton(g, folderBtnRect, "目录", _fontSmall, false);
        _hitRegions.Add(new HitRegion(folderBtnRect, "header-folder", SelectDownloadFolder, $"保存目录：{dm.DownloadDirectory}"));

        if (active > 0 || paused > 0)
        {
            string pauseLabel = active > 0 ? "全部暂停" : "全部继续";
            int pauseW = MeasurePillWidth(g, pauseLabel, _fontSmall, S(24));
            rightX -= S(8) + pauseW;
            var pauseRect = new Rectangle(rightX, btnY, pauseW, btnH);
            DrawGlassPillButton(g, pauseRect, pauseLabel, _fontSmall, false);
            _hitRegions.Add(new HitRegion(pauseRect, "header-master-pause", () =>
            {
                if (dm.ActiveCount > 0) dm.PauseAll();
                else dm.ResumeAll();
                Invalidate();
            }));
        }

        // Title + active dot + telemetry
        int titleX = badgeRect.Right + S(12);
        int maxTitleW = Math.Max(S(80), rightX - titleX - S(10));
        var titleRect = new Rectangle(titleX, rect.Y + S(11), maxTitleW, S(22));
        DrawUiText(g, "Bssist", _fontTitle, titleRect, Color.FromArgb(245, 245, 247));
        int titleW = MeasureUiTextWidth(g, "Bssist", _fontTitle);

        int dotD = S(6);
        using (var dotBrush = new SolidBrush(active > 0 ? Color.FromArgb(235, 255, 255, 255) : Color.FromArgb(75, 255, 255, 255)))
        {
            g.FillEllipse(dotBrush, titleX + titleW + S(7), rect.Y + S(19), dotD, dotD);
        }

        // Vector down arrow + speed text
        int arrowSz = S(10);
        DrawVectorIcon(g, VectorIconKind.DownloadArrow, new Rectangle(titleX, rect.Y + S(39), arrowSz, arrowSz), Color.FromArgb(162, 162, 174), Sf(1.5f));

        string telemetry = DownloadTaskItem.FormatSpeed(speed);
        if (active > 0) telemetry += $" · {active} 项进行中";
        else if (paused > 0) telemetry += $" · {paused} 项已暂停";
        var teleRect = new Rectangle(titleX + arrowSz + S(4), rect.Y + S(34), Math.Max(S(60), maxTitleW - arrowSz - S(4)), S(20));
        DrawUiText(g, telemetry, _fontSmall, teleRect, Color.FromArgb(162, 162, 174));

        // Unauthenticated login prompt banner
        if (string.IsNullOrWhiteSpace(_sessdata))
        {
            int dividerY = rect.Y + S(64);
            using var divPen = new Pen(Color.FromArgb(28, 255, 255, 255), 1f);
            g.DrawLine(divPen, rect.X + 1, dividerY, rect.Right - 1, dividerY);

            int scanBtnW = MeasurePillWidth(g, "扫码登录", _fontSmall, S(24));
            int scanBtnH = S(26);
            var scanBtnRect = new Rectangle(rect.Right - S(14) - scanBtnW, dividerY + (S(40) - scanBtnH) / 2, scanBtnW, scanBtnH);
            DrawGlassPillButton(g, scanBtnRect, "扫码登录", _fontSmall, true);

            var bannerTextRect = new Rectangle(rect.X + S(14), dividerY, scanBtnRect.Left - rect.X - S(24), S(40));
            DrawUiText(g, "登录哔哩哔哩账号以解锁 1080P60 / 4K / 8K 高清画质", _fontSmall,
                bannerTextRect, Color.FromArgb(192, 192, 204));

            _hitRegions.Add(new HitRegion(new Rectangle(rect.X, dividerY + 1, rect.Width, S(39)), "banner-login", OpenAuthModal));
        }
    }

    private List<(Rectangle Rect, int Index)> LayoutWrappedPills(Graphics g, IReadOnlyList<(string Label, bool HasIcon)> items, int startX, int startY, int maxX, out int bottomY)
    {
        var result = new List<(Rectangle, int)>(items.Count);
        int pillH = S(26);
        int gapX = S(8);
        int gapY = S(8);
        int x = startX;
        int y = startY;

        for (int i = 0; i < items.Count; i++)
        {
            int pw = MeasurePillWidth(g, items[i].Label, _fontSmall, S(22), items[i].HasIcon);
            if (x > startX && x + pw > maxX)
            {
                x = startX;
                y += pillH + gapY;
            }
            result.Add((new Rectangle(x, y, pw, pillH), i));
            x += pw + gapX;
        }

        bottomY = (items.Count > 0 ? y + pillH : startY + pillH) + S(11);
        return result;
    }

    private int MeasureInputCardHeight(Graphics g, int cardW)
    {
        int h = S(50);
        if (!string.IsNullOrEmpty(_errorMessage))
            h += S(36);
        if (_resolvedVideo is not null)
        {
            h += S(70);
            var qItems = _qualities.Select(q => (q.Label, q.RequiresAuth)).ToList();
            _ = LayoutWrappedPills(g, qItems, S(58), S(11), cardW - S(14), out int qSectionH);
            h += qSectionH;

            if (_resolvedVideo.Pages.Count > 1)
            {
                var pItems = _resolvedVideo.Pages.Select(p => (p.DisplayLabel, false)).ToList();
                _ = LayoutWrappedPills(g, pItems, S(68), S(11), cardW - S(14), out int pSectionH);
                h += pSectionH;
            }
        }
        return h;
    }

    private void DrawInputCardContents(Graphics g, Rectangle rect)
    {
        int rowH = S(50);
        int rowY = rect.Y;

        var (clearRect, pasteRect, resolveRect, leftmostBtnX) = ComputeInputButtonsLayout(rect);
        var wellRect = ComputeUrlWellRect(rect, leftmostBtnX);

        using (var wellPath = CreateRoundedRectPath(wellRect, Sf(8f)))
        using (var wellFill = new SolidBrush(Color.FromArgb(28, 28, 33)))
        using (var wellPen = new Pen(_urlInputBox.Focused ? Color.FromArgb(105, 255, 255, 255) : Color.FromArgb(38, 255, 255, 255), 1f))
        {
            g.FillPath(wellFill, wellPath);
            g.DrawPath(wellPen, wellPath);
        }

        // Draw crisp GDI+ placeholder when URL box is empty & unfocused; clicking well focuses the native Win32 EDIT!
        if (!_urlHostPanel.Visible)
        {
            var phRect = new Rectangle(wellRect.X + S(10), wellRect.Y, wellRect.Width - S(20), wellRect.Height);
            DrawUiText(g, "输入或粘贴哔哩哔哩 / YouTube 视频链接", _fontInput, phRect, Color.FromArgb(118, 118, 130));
            _hitRegions.Add(new HitRegion(wellRect, "input-well-focus", FocusUrlInput));
        }

        int iconSz = S(15);
        DrawLinkChainIcon(g, new Rectangle(rect.X + S(14), rowY + (rowH - iconSz) / 2, iconSz, iconSz), Color.FromArgb(155, 245, 245, 247), Sf(1.6f));

        string resolveLabel = _isResolving ? "..." : "解析";
        DrawGlassPillButton(g, resolveRect, resolveLabel, _fontSmall, true, enabled: !_isResolving);
        if (!_isResolving)
            _hitRegions.Add(new HitRegion(resolveRect, "input-resolve", () => _ = ResolveInputAsync()));

        DrawGlassPillButton(g, pasteRect, "粘贴", _fontSmall, false);
        _hitRegions.Add(new HitRegion(pasteRect, "input-paste", PasteAndResolve, "粘贴剪贴板链接并立即解析"));

        if (!clearRect.IsEmpty)
        {
            DrawGlassPillButton(g, clearRect, "", _fontSmall, false, centerIcon: VectorIconKind.Close);
            _hitRegions.Add(new HitRegion(clearRect, "input-clear", ClearUrlInput, "清空输入"));
        }

        int curY = rowY + rowH;

        // Error banner
        if (!string.IsNullOrEmpty(_errorMessage))
        {
            using var divPen = new Pen(Color.FromArgb(28, 255, 255, 255), 1f);
            g.DrawLine(divPen, rect.X + 1, curY, rect.Right - 1, curY);

            int errH = S(36);
            int disSz = S(24);
            var dismissRect = new Rectangle(rect.Right - S(14) - disSz, curY + (errH - disSz) / 2, disSz, disSz);
            DrawGlassPillButton(g, dismissRect, "", _fontSmall, false, centerIcon: VectorIconKind.Close);
            _hitRegions.Add(new HitRegion(dismissRect, "error-dismiss", () => { _errorMessage = null; Invalidate(); }));

            DrawUiText(g, _errorMessage, _fontSmall,
                new Rectangle(rect.X + S(14), curY, dismissRect.Left - rect.X - S(22), errH),
                Color.FromArgb(220, 220, 230));

            curY += errH;
        }

        if (_resolvedVideo is null) return;

        // Resolved Video Preview Row
        using (var divPen = new Pen(Color.FromArgb(28, 255, 255, 255), 1f))
            g.DrawLine(divPen, rect.X + 1, curY, rect.Right - 1, curY);

        int prevH = S(70);
        int covW = S(76);
        int covH = S(48);
        var coverRect = new Rectangle(rect.X + S(14), curY + (prevH - covH) / 2, covW, covH);
        using (var coverPath = CreateRoundedRectPath(coverRect, Sf(7f)))
        {
            using var phBrush = new SolidBrush(Color.FromArgb(30, 255, 255, 255));
            g.FillPath(phBrush, coverPath);
            if (_coverImage is not null)
            {
                var prevClip = g.Clip;
                g.SetClip(coverPath);
                g.DrawImage(_coverImage, coverRect);
                g.Clip = prevClip;
            }
        }

        string dlLabel = _selectedCids.Count > 1 ? $"下载 ({_selectedCids.Count})" : "下载";
        int dlBtnW = Math.Max(S(86), MeasurePillWidth(g, dlLabel, _fontBodyMedium, S(28), hasLeadingIcon: true));
        int dlBtnH = S(34);
        var dlRect = new Rectangle(rect.Right - S(14) - dlBtnW, curY + (prevH - dlBtnH) / 2, dlBtnW, dlBtnH);
        bool canDownload = _selectedQuality is not null && !_selectedQuality.RequiresAuth;
        DrawGlassPillButton(g, dlRect, dlLabel, _fontBodyMedium, true, enabled: canDownload, leadingIcon: VectorIconKind.DownloadArrow);
        if (canDownload)
            _hitRegions.Add(new HitRegion(dlRect, "trigger-download", () => _ = TriggerDownloadAsync()));

        int metaLeft = coverRect.Right + S(14);
        int metaWidth = Math.Max(S(80), dlRect.Left - metaLeft - S(12));
        DrawUiText(g, _resolvedVideo.Title, _fontBodyMedium,
            new Rectangle(metaLeft, curY + S(12), metaWidth, S(22)),
            Color.FromArgb(245, 245, 247));

        string badgeTxt = _resolvedVideo.Platform.BadgeText();
        int pBadgeW = MeasurePillWidth(g, badgeTxt, _fontBadge, S(14));
        int pBadgeH = S(20);
        var pBadgeRect = new Rectangle(metaLeft, curY + S(38), pBadgeW, pBadgeH);
        using (var pPath = CreateRoundedRectPath(pBadgeRect, Sf(4.5f)))
        using (var pFill = new SolidBrush(Color.FromArgb(34, 255, 255, 255)))
        {
            g.FillPath(pFill, pPath);
        }
        DrawUiText(g, badgeTxt, _fontBadge, pBadgeRect, Color.FromArgb(220, 220, 228), StringAlignment.Center);

        string metaText = $"{_resolvedVideo.OwnerName} · {FormatDuration(_resolvedVideo.Duration)}" +
                          (_resolvedVideo.Pages.Count > 1 ? $" · 共{_resolvedVideo.Pages.Count}集" : "");
        DrawUiText(g, metaText, _fontSmall,
            new Rectangle(pBadgeRect.Right + S(8), curY + S(38), Math.Max(S(40), metaWidth - pBadgeW - S(8)), S(20)),
            Color.FromArgb(156, 156, 168));

        curY += prevH;

        // Quality Pills Row
        using (var divPen = new Pen(Color.FromArgb(28, 255, 255, 255), 1f))
            g.DrawLine(divPen, rect.X + 1, curY, rect.Right - 1, curY);

        DrawUiText(g, "画质", _fontSmall,
            new Rectangle(rect.X + S(14), curY + S(11), S(40), S(26)),
            Color.FromArgb(142, 142, 154));

        var qItems = _qualities.Select(q => (q.Label, q.RequiresAuth)).ToList();
        var qLayout = LayoutWrappedPills(g, qItems, rect.X + S(58), curY + S(11), rect.Right - S(14), out int qNextY);
        foreach (var (pillRect, idx) in qLayout)
        {
            var opt = _qualities[idx];
            bool selected = _selectedQuality?.Id == opt.Id && !opt.RequiresAuth;
            string key = $"q-{opt.Id}";
            DrawGlassPillButton(g, pillRect, opt.Label, _fontSmall, selected, dimmed: opt.RequiresAuth,
                leadingIcon: opt.RequiresAuth ? VectorIconKind.Lock : VectorIconKind.None);
            var captured = opt;
            _hitRegions.Add(new HitRegion(pillRect, key, () => OnQualityClicked(captured), captured.DetailTooltip));
        }
        curY = qNextY;

        // Multi-part Episode Pills Row
        if (_resolvedVideo.Pages.Count > 1)
        {
            using (var divPen = new Pen(Color.FromArgb(28, 255, 255, 255), 1f))
                g.DrawLine(divPen, rect.X + 1, curY, rect.Right - 1, curY);

            string toggleTxt = _selectedCids.Count == _resolvedVideo.Pages.Count ? "单选" : "全选";
            var toggleRect = new Rectangle(rect.X + S(14), curY + S(11), S(48), S(26));
            DrawGlassPillButton(g, toggleRect, toggleTxt, _fontSmall, false);
            _hitRegions.Add(new HitRegion(toggleRect, "pages-toggle-all", ToggleAllPages));

            var pItems = _resolvedVideo.Pages.Select(p => (p.DisplayLabel, false)).ToList();
            var pLayout = LayoutWrappedPills(g, pItems, rect.X + S(68), curY + S(11), rect.Right - S(14), out _);
            foreach (var (pillRect, idx) in pLayout)
            {
                var page = _resolvedVideo.Pages[idx];
                bool selected = _selectedCids.Contains(page.Cid);
                string key = $"page-{page.Cid}";
                DrawGlassPillButton(g, pillRect, page.DisplayLabel, _fontSmall, selected);
                var capturedPage = page;
                _hitRegions.Add(new HitRegion(pillRect, key, () => _ = OnPageClickedAsync(capturedPage), capturedPage.Part));
            }
        }
    }

    private void DrawQueueCardContents(Graphics g, Rectangle rect)
    {
        var tasks = DownloadManager.Shared.Tasks;
        if (tasks.Count == 0)
        {
            int cx = rect.X + rect.Width / 2;
            int cy = rect.Y + rect.Height / 2;
            int tvSz = S(34);
            DrawLittleTvIcon(g, new Rectangle(cx - tvSz / 2, cy - S(26), tvSz, tvSz), Color.FromArgb(52, 255, 255, 255), Sf(1.8f));
            DrawUiText(g, "暂无下载任务", _fontSmall,
                new Rectangle(rect.X, cy + S(14), rect.Width, S(24)),
                Color.FromArgb(112, 112, 124), StringAlignment.Center);
            _maxQueueScroll = 0;
            _queueScrollOffset = 0;
            return;
        }

        int rowH = S(62);
        int totalH = tasks.Count * rowH;
        _maxQueueScroll = Math.Max(0, totalH - rect.Height);
        _queueScrollOffset = Math.Clamp(_queueScrollOffset, 0, _maxQueueScroll);

        using var clipPath = CreateRoundedRectPath(rect, Sf(15f));
        var savedClip = g.Clip;
        g.SetClip(clipPath);

        int y = rect.Y - _queueScrollOffset;
        for (int i = 0; i < tasks.Count; i++)
        {
            var item = tasks[i];
            var rowRect = new Rectangle(rect.X, y, rect.Width, rowH);
            if (rowRect.Bottom >= rect.Top && rowRect.Top <= rect.Bottom)
            {
                DrawTaskRow(g, rowRect, item, i < tasks.Count - 1, rect);
            }
            y += rowH;
        }

        if (_maxQueueScroll > 0)
        {
            float ratio = (float)rect.Height / totalH;
            int thumbH = Math.Max(S(28), (int)(rect.Height * ratio));
            int thumbY = rect.Y + (int)((rect.Height - thumbH) * ((float)_queueScrollOffset / _maxQueueScroll));
            using var sbBrush = new SolidBrush(Color.FromArgb(65, 255, 255, 255));
            using var sbPath = CreateRoundedRectPath(new Rectangle(rect.Right - S(6), thumbY + S(5), S(3), Math.Max(S(14), thumbH - S(10))), Sf(1.5f));
            g.FillPath(sbBrush, sbPath);
        }

        g.Clip = savedClip;
    }

    private void DrawTaskRow(Graphics g, Rectangle rowRect, DownloadTaskItem item, bool drawDivider, Rectangle clipBounds)
    {
        // Status indicator dot/check on left
        int indSz = S(8);
        int indX = rowRect.X + S(16);
        int indY = rowRect.Y + (rowRect.Height - indSz) / 2;
        using (var indBrush = new SolidBrush(item.IsRunning ? Color.FromArgb(240, 255, 255, 255) : Color.FromArgb(115, 255, 255, 255)))
        {
            if (item.IsCompleted)
            {
                using var checkPen = new Pen(Color.FromArgb(235, 255, 255, 255), Sf(1.8f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLines(checkPen, [new PointF(indX - S(1), indY + S(4)), new PointF(indX + S(2), indY + S(7)), new PointF(indX + S(8), indY + S(1))]);
            }
            else
            {
                g.FillEllipse(indBrush, indX, indY, indSz, indSz);
            }
        }

        // Right-side vector action buttons
        int btnSz = S(28);
        int btnY = rowRect.Y + (rowRect.Height - btnSz) / 2;
        int btnGap = S(6);
        int btnRight = rowRect.Right - S(14);

        var removeRect = new Rectangle(btnRight - btnSz, btnY, btnSz, btnSz);
        string rmKey = $"task-rm-{item.Id}";
        DrawGlassPillButton(g, removeRect, "", _fontSmall, false, centerIcon: VectorIconKind.Close);
        RegisterClippedHitRegion(removeRect, clipBounds, rmKey, () => DownloadManager.Shared.Remove(item), "移除任务");
        btnRight = removeRect.Left - btnGap;

        if (item.IsFailed)
        {
            var retryRect = new Rectangle(btnRight - btnSz, btnY, btnSz, btnSz);
            string rtKey = $"task-rt-{item.Id}";
            DrawGlassPillButton(g, retryRect, "", _fontSmall, false, centerIcon: VectorIconKind.Retry);
            RegisterClippedHitRegion(retryRect, clipBounds, rtKey, () => DownloadManager.Shared.Retry(item), "重试下载");
            btnRight = retryRect.Left - btnGap;
        }

        if (item.IsCompleted)
        {
            int rvW = MeasurePillWidth(g, "打开目录", _fontBadge, S(16));
            var revealRect = new Rectangle(btnRight - rvW, btnY, rvW, btnSz);
            string rvKey = $"task-rv-{item.Id}";
            DrawGlassPillButton(g, revealRect, "打开目录", _fontBadge, false);
            RegisterClippedHitRegion(revealRect, clipBounds, rvKey, () => RevealTaskFile(item), "在资源管理器中显示");
            btnRight = revealRect.Left - btnGap;

            var playRect = new Rectangle(btnRight - btnSz, btnY, btnSz, btnSz);
            string plKey = $"task-pl-{item.Id}";
            DrawGlassPillButton(g, playRect, "", _fontSmall, false, centerIcon: VectorIconKind.Play);
            RegisterClippedHitRegion(playRect, clipBounds, plKey, () => PlayTaskFile(item), "播放文件");
            btnRight = playRect.Left - btnGap;
        }

        if (item.CanPauseOrResume)
        {
            var prRect = new Rectangle(btnRight - btnSz, btnY, btnSz, btnSz);
            string prKey = $"task-pr-{item.Id}";
            DrawGlassPillButton(g, prRect, "", _fontBadge, false,
                centerIcon: item.IsPaused ? VectorIconKind.Play : VectorIconKind.Pause);
            RegisterClippedHitRegion(prRect, clipBounds, prKey, () => DownloadManager.Shared.TogglePauseResume(item), item.PauseResumeTooltip);
            btnRight = prRect.Left - btnGap;
        }

        int contentLeft = rowRect.X + S(36);
        int contentRight = btnRight - S(10);
        int contentW = Math.Max(S(100), contentRight - contentLeft);

        var rowDblClickRect = Rectangle.Intersect(new Rectangle(rowRect.X, rowRect.Y, Math.Max(S(40), contentRight - rowRect.X), rowRect.Height), clipBounds);
        if (rowDblClickRect.Width > S(20) && rowDblClickRect.Height > S(12))
        {
            _taskRowDoubleClickRegions.Add((rowDblClickRect, item));
        }

        int badgeRight = contentRight;
        int badgeH = S(18);
        int badgeY = rowRect.Y + S(10);

        int qBadgeW = MeasurePillWidth(g, item.Quality.Label, _fontBadge, S(14));
        var qBadgeRect = new Rectangle(badgeRight - qBadgeW, badgeY, qBadgeW, badgeH);
        using (var qbPath = CreateRoundedRectPath(qBadgeRect, Sf(4.5f)))
        using (var qbFill = new SolidBrush(Color.FromArgb(28, 255, 255, 255)))
        using (var qbPen = new Pen(Color.FromArgb(40, 255, 255, 255), 1f))
        {
            g.FillPath(qbFill, qbPath);
            g.DrawPath(qbPen, qbPath);
        }
        DrawUiText(g, item.Quality.Label, _fontBadge, qBadgeRect, Color.FromArgb(210, 210, 220), StringAlignment.Center);
        badgeRight = qBadgeRect.Left - S(6);

        if (item.IsYouTube)
        {
            int ytW = MeasurePillWidth(g, "YT", _fontBadge, S(12));
            var ytRect = new Rectangle(badgeRight - ytW, badgeY, ytW, badgeH);
            using var ytPath = CreateRoundedRectPath(ytRect, Sf(4.5f));
            using var ytFill = new SolidBrush(Color.FromArgb(28, 255, 255, 255));
            g.FillPath(ytFill, ytPath);
            DrawUiText(g, "YT", _fontBadge, ytRect, Color.FromArgb(210, 210, 220), StringAlignment.Center);
            badgeRight = ytRect.Left - S(6);
        }

        int titleW = Math.Max(S(60), badgeRight - contentLeft - S(8));
        DrawUiText(g, item.DisplayTitle, _fontBody,
            new Rectangle(contentLeft, rowRect.Y + S(8), titleW, S(21)),
            Color.FromArgb(245, 245, 247));

        DrawUiText(g, item.TelemetryText, _fontSmall,
            new Rectangle(contentLeft, rowRect.Y + S(29), contentW, S(18)),
            Color.FromArgb(156, 156, 168));

        int barH = Math.Max(2, S(3));
        int barY = rowRect.Y + S(51);
        using (var bgBrush = new SolidBrush(Color.FromArgb(32, 255, 255, 255)))
            g.FillRectangle(bgBrush, new Rectangle(contentLeft, barY, contentW, barH));

        int fillW = (int)Math.Round(contentW * Math.Clamp(item.ProgressPercent / 100.0, 0.0, 1.0));
        if (fillW > 0)
        {
            using var fgBrush = new SolidBrush(Color.FromArgb(235, 235, 242));
            g.FillRectangle(fgBrush, new Rectangle(contentLeft, barY, fillW, barH));
        }

        if (drawDivider)
        {
            using var divPen = new Pen(Color.FromArgb(22, 255, 255, 255), 1f);
            g.DrawLine(divPen, contentLeft, rowRect.Bottom - 1, rowRect.Right - S(14), rowRect.Bottom - 1);
        }
    }

    private void RegisterClippedHitRegion(Rectangle bounds, Rectangle clip, string key, Action action, string? tooltip = null)
    {
        var visible = Rectangle.Intersect(bounds, clip);
        if (visible.Width > S(4) && visible.Height > S(4))
            _hitRegions.Add(new HitRegion(visible, key, action, tooltip));
    }

    private void DrawBottomStatusBar(Graphics g, Rectangle rect)
    {
        bool hasAuth = !string.IsNullOrWhiteSpace(_sessdata);
        int dotSz = S(6);
        using (var dotBrush = new SolidBrush(hasAuth ? Color.FromArgb(225, 255, 255, 255) : Color.FromArgb(85, 255, 255, 255)))
        {
            g.FillEllipse(dotBrush, rect.X, rect.Y + (rect.Height - dotSz) / 2, dotSz, dotSz);
        }

        int dotTargetSz = S(24);
        var dotHitRect = new Rectangle(rect.Right - dotTargetSz, rect.Y + (rect.Height - dotTargetSz) / 2, dotTargetSz, dotTargetSz);
        float eggD = Sf(7f);
        using (var eggDotBrush = new SolidBrush(Color.FromArgb(220, 255, 255, 255)))
        {
            g.FillEllipse(eggDotBrush, dotHitRect.X + (dotTargetSz - eggD) / 2f, dotHitRect.Y + (dotTargetSz - eggD) / 2f, eggD, eggD);
        }
        _hitRegions.Add(new HitRegion(dotHitRect, "easter-egg-dot", () =>
        {
            _showEasterEgg = !_showEasterEgg;
            Invalidate();
        }));

        int rightLimitX = dotHitRect.Left - S(8);
        if (DownloadManager.Shared.Tasks.Any(t => t.IsCompleted))
        {
            int clearW = MeasurePillWidth(g, "清理已完成", _fontSmall, S(20));
            int clearH = S(24);
            var clearBtnRect = new Rectangle(rightLimitX - clearW, rect.Y + (rect.Height - clearH) / 2, clearW, clearH);
            DrawGlassPillButton(g, clearBtnRect, "清理已完成", _fontSmall, false);
            _hitRegions.Add(new HitRegion(clearBtnRect, "clear-completed", () => DownloadManager.Shared.ClearCompleted()));
            rightLimitX = clearBtnRect.Left - S(10);
        }

        string authStatus = _accountInfo is not null
            ? (_accountInfo.IsVip ? $"已登录：{_accountInfo.Uname}（大会员）" : $"已登录：{_accountInfo.Uname}")
            : (hasAuth ? "已配置登录凭据" : "未登录（点击扫码）");

        int authW = Math.Min(MeasureUiTextWidth(g, authStatus, _fontSmall) + S(6), S(230));
        var authRect = new Rectangle(rect.X + S(12), rect.Y, authW, rect.Height);
        DrawUiText(g, authStatus, _fontSmall, authRect, Color.FromArgb(162, 162, 174));
        _hitRegions.Add(new HitRegion(new Rectangle(rect.X, rect.Y, authRect.Right - rect.X, rect.Height), "bottom-auth", OpenAuthModal));

        string folderName = DownloadManager.Shared.DownloadDirectoryName;
        if (string.IsNullOrEmpty(folderName)) folderName = DownloadManager.Shared.DownloadDirectory;
        int folderLeft = authRect.Right + S(6);
        if (rightLimitX > folderLeft + S(40))
        {
            DrawUiText(g, $"· 保存至：{folderName}", _fontSmall,
                new Rectangle(folderLeft, rect.Y, rightLimitX - folderLeft, rect.Height),
                Color.FromArgb(120, 120, 132));
        }
    }

    private void DrawEasterEggFloatingCard(Graphics g, Rectangle bottomRect)
    {
        DateTime startDate = new(2024, 1, 30);
        int days = Math.Max(0, (DateTime.Today - startDate).Days);
        string line1 = "作者：Eric_Wu";
        string line2 = $"Eric与Eva认识{days}天，我们是永远的最好的朋友！";

        int s2W = MeasureUiTextWidth(g, line2, _fontBody);
        int cardW = Math.Max(S(290), s2W + S(34));
        int cardH = S(66);
        var cardRect = new Rectangle(bottomRect.Right - cardW, bottomRect.Top - cardH - S(8), cardW, cardH);

        using (var path = CreateRoundedRectPath(cardRect, Sf(12f)))
        using (var bg = new SolidBrush(Color.FromArgb(248, 26, 26, 30)))
        using (var rim = new LinearGradientBrush(cardRect, Color.FromArgb(90, 255, 255, 255), Color.FromArgb(32, 255, 255, 255), LinearGradientMode.ForwardDiagonal))
        using (var pen = new Pen(rim, 1f))
        {
            g.FillPath(bg, path);
            g.DrawPath(pen, path);
        }

        DrawUiText(g, line1, _fontBodyMedium,
            new Rectangle(cardRect.X + S(16), cardRect.Y + S(11), cardRect.Width - S(32), S(22)),
            Color.FromArgb(245, 245, 247));
        DrawUiText(g, line2, _fontBody,
            new Rectangle(cardRect.X + S(16), cardRect.Y + S(35), cardRect.Width - S(32), S(22)),
            Color.FromArgb(192, 192, 204));
    }

    private void DrawAuthModalOverlay(Graphics g, Rectangle client)
    {
        using (var dim = new SolidBrush(Color.FromArgb(165, 0, 0, 0)))
            g.FillRectangle(dim, client);

        int modalW = S(304);
        int modalH = _accountInfo is not null ? S(178) : (_showManualCookieMode ? S(190) : S(318));
        var cardRect = new Rectangle((client.Width - modalW) / 2, (client.Height - modalH) / 2, modalW, modalH);

        _hitRegions.Add(new HitRegion(client, "modal-backdrop", CloseAuthModal));
        _hitRegions.Add(new HitRegion(cardRect, "modal-card", () => { }));

        using (var path = CreateRoundedRectPath(cardRect, Sf(16f)))
        using (var bg = new SolidBrush(Color.FromArgb(250, 25, 25, 30)))
        using (var rim = new LinearGradientBrush(cardRect, Color.FromArgb(88, 255, 255, 255), Color.FromArgb(28, 255, 255, 255), LinearGradientMode.ForwardDiagonal))
        using (var pen = new Pen(rim, 1f))
        {
            g.FillPath(bg, path);
            g.DrawPath(pen, path);
        }

        if (_accountInfo is not null)
        {
            DrawUiText(g, _accountInfo.Uname, _fontTitle,
                new Rectangle(cardRect.X + S(20), cardRect.Y + S(28), cardRect.Width - S(40), S(28)),
                Color.FromArgb(245, 245, 247), StringAlignment.Center);

            if (_accountInfo.IsVip)
            {
                int vw = S(62);
                int vh = S(22);
                var vipRect = new Rectangle(cardRect.X + (cardRect.Width - vw) / 2, cardRect.Y + S(64), vw, vh);
                using var vp = CreateRoundedRectPath(vipRect, Sf(5f));
                using var vf = new SolidBrush(Color.FromArgb(240, 255, 255, 255));
                g.FillPath(vf, vp);
                DrawUiText(g, "大会员", _fontBadge, vipRect, Color.FromArgb(17, 17, 20), StringAlignment.Center);
            }

            int btnW = S(120);
            int btnH = S(32);
            int btnY = cardRect.Bottom - S(22) - btnH;
            var logoutRect = new Rectangle(cardRect.X + S(24), btnY, btnW, btnH);
            DrawGlassPillButton(g, logoutRect, "退出登录", _fontSmall, false);
            _hitRegions.Add(new HitRegion(logoutRect, "modal-logout", () => _ = LogoutAsync()));

            var closeRect = new Rectangle(cardRect.Right - S(24) - btnW, btnY, btnW, btnH);
            DrawGlassPillButton(g, closeRect, "关闭", _fontSmall, true);
            _hitRegions.Add(new HitRegion(closeRect, "modal-close", CloseAuthModal));
        }
        else if (_showManualCookieMode)
        {
            DrawUiText(g, "粘贴凭据 (SESSDATA)", _fontBodyMedium,
                new Rectangle(cardRect.X + S(20), cardRect.Y + S(20), cardRect.Width - S(40), S(26)),
                Color.FromArgb(232, 232, 240), StringAlignment.Center);

            var boxFrame = new Rectangle(cardRect.X + S(20), cardRect.Y + S(60), cardRect.Width - S(40), S(36));
            using (var bfPath = CreateRoundedRectPath(boxFrame, Sf(8f)))
            using (var bfFill = new SolidBrush(Color.FromArgb(34, 34, 40)))
            using (var bfPen = new Pen(Color.FromArgb(60, 255, 255, 255), 1f))
            {
                g.FillPath(bfFill, bfPath);
                g.DrawPath(bfPen, bfPath);
            }

            int btnW = S(124);
            int btnH = S(32);
            int btnY = cardRect.Bottom - S(22) - btnH;
            var backRect = new Rectangle(cardRect.X + S(20), btnY, btnW, btnH);
            DrawGlassPillButton(g, backRect, "返回扫码", _fontSmall, false);
            _hitRegions.Add(new HitRegion(backRect, "modal-back-qr", () =>
            {
                _showManualCookieMode = false;
                LayoutNativeInputs();
                _ = StartQrLoginFlowAsync();
                Invalidate();
            }));

            var okRect = new Rectangle(cardRect.Right - S(20) - btnW, btnY, btnW, btnH);
            DrawGlassPillButton(g, okRect, "确认", _fontSmall, true);
            _hitRegions.Add(new HitRegion(okRect, "modal-confirm-cookie", () => _ = ConfirmManualCookieAsync()));
        }
        else
        {
            int qrSz = S(186);
            var qrBox = new Rectangle(cardRect.X + (cardRect.Width - qrSz) / 2, cardRect.Y + S(22), qrSz, qrSz);
            using (var qp = CreateRoundedRectPath(qrBox, Sf(12f)))
            using (var qf = new SolidBrush(Color.White))
            {
                g.FillPath(qf, qp);
            }

            if (_qrBitmap is not null)
            {
                var prevInterp = g.InterpolationMode;
                var prevOffset = g.PixelOffsetMode;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                int pad = S(6);
                g.DrawImage(_qrBitmap, new Rectangle(qrBox.X + pad, qrBox.Y + pad, qrBox.Width - pad * 2, qrBox.Height - pad * 2));
                g.InterpolationMode = prevInterp;
                g.PixelOffsetMode = prevOffset;
            }
            else
            {
                DrawUiText(g, "加载中...", _fontSmall, qrBox, Color.FromArgb(90, 90, 98), StringAlignment.Center);
            }

            DrawUiText(g, _qrStatusText, _fontSmall,
                new Rectangle(cardRect.X + S(18), qrBox.Bottom + S(10), cardRect.Width - S(36), S(38)),
                Color.FromArgb(192, 192, 204), StringAlignment.Center, StringAlignment.Center, wordWrap: true);

            int btnW = S(80);
            int btnH = S(30);
            int btnGap = S(10);
            int totalBtnsW = btnW * 3 + btnGap * 2;
            int startBtnX = cardRect.X + (cardRect.Width - totalBtnsW) / 2;
            int btnY = cardRect.Bottom - S(20) - btnH;

            var refreshRect = new Rectangle(startBtnX, btnY, btnW, btnH);
            DrawGlassPillButton(g, refreshRect, "刷新", _fontSmall, false);
            _hitRegions.Add(new HitRegion(refreshRect, "modal-qr-refresh", () => _ = StartQrLoginFlowAsync()));

            var cookieRect = new Rectangle(startBtnX + btnW + btnGap, btnY, btnW, btnH);
            DrawGlassPillButton(g, cookieRect, "凭据", _fontSmall, false);
            _hitRegions.Add(new HitRegion(cookieRect, "modal-to-cookie", () =>
            {
                _qrPollCts?.Cancel();
                _showManualCookieMode = true;
                _cookieInputBox.Text = _sessdata;
                LayoutNativeInputs();
                _cookieInputBox.Focus();
                Invalidate();
            }));

            var closeRect = new Rectangle(startBtnX + (btnW + btnGap) * 2, btnY, btnW, btnH);
            DrawGlassPillButton(g, closeRect, "关闭", _fontSmall, false);
            _hitRegions.Add(new HitRegion(closeRect, "modal-qr-close", CloseAuthModal));
        }
    }

    private void DrawLiquidGlassCard(Graphics g, Rectangle rect, float radius)
    {
        if (rect.Width <= 2 || rect.Height <= 2) return;
        using var path = CreateRoundedRectPath(rect, radius);
        using var surface = new LinearGradientBrush(rect,
            Color.FromArgb(34, 255, 255, 255),
            Color.FromArgb(14, 255, 255, 255),
            LinearGradientMode.ForwardDiagonal);
        using var rim = new LinearGradientBrush(rect,
            Color.FromArgb(72, 255, 255, 255),
            Color.FromArgb(24, 255, 255, 255),
            LinearGradientMode.ForwardDiagonal);
        using var pen = new Pen(rim, 1f);

        g.FillPath(surface, path);
        g.DrawPath(pen, path);
    }

    private void DrawGlassPillButton(
        Graphics g,
        Rectangle rect,
        string text,
        Font font,
        bool prominent,
        bool enabled = true,
        bool dimmed = false,
        VectorIconKind leadingIcon = VectorIconKind.None,
        VectorIconKind centerIcon = VectorIconKind.None)
    {
        bool hovered = enabled && rect.Contains(_mousePos);
        bool pressed = hovered && _mouseDown;

        Color fill;
        Color fg;
        Color border;

        if (prominent)
        {
            fill = !enabled ? Color.FromArgb(110, 255, 255, 255)
                 : pressed ? Color.FromArgb(210, 255, 255, 255)
                 : hovered ? Color.FromArgb(255, 255, 255, 255)
                 : Color.FromArgb(238, 255, 255, 255);
            fg = Color.FromArgb(17, 17, 20);
            border = Color.FromArgb(130, 255, 255, 255);
        }
        else
        {
            fill = pressed ? Color.FromArgb(58, 255, 255, 255)
                 : hovered ? Color.FromArgb(42, 255, 255, 255)
                 : Color.FromArgb(24, 255, 255, 255);
            fg = dimmed ? Color.FromArgb(145, 235, 235, 242) : Color.FromArgb(238, 238, 244);
            border = Color.FromArgb(46, 255, 255, 255);
        }

        using var path = CreateRoundedRectPath(rect, Sf(7.5f));
        using var brush = new SolidBrush(fill);
        using var pen = new Pen(border, 1f);
        g.FillPath(brush, path);
        g.DrawPath(pen, path);

        if (centerIcon != VectorIconKind.None)
        {
            int isz = S(11);
            DrawVectorIcon(g, centerIcon, new Rectangle(rect.X + (rect.Width - isz) / 2, rect.Y + (rect.Height - isz) / 2, isz, isz), fg, Sf(1.7f));
            return;
        }

        if (leadingIcon != VectorIconKind.None)
        {
            int isz = S(11);
            int textW = MeasureUiTextWidth(g, text, font);
            int gap = S(5);
            int totalW = isz + gap + textW;
            int startX = rect.X + (rect.Width - totalW) / 2;
            DrawVectorIcon(g, leadingIcon, new Rectangle(startX, rect.Y + (rect.Height - isz) / 2, isz, isz), fg, Sf(1.6f));
            DrawUiText(g, text, font, new Rectangle(startX + isz + gap, rect.Y, textW + S(6), rect.Height), fg);
            return;
        }

        DrawUiText(g, text, font, rect, fg, StringAlignment.Center);
    }

    private static void DrawVectorIcon(Graphics g, VectorIconKind kind, Rectangle r, Color color, float strokeWidth)
    {
        using var pen = new Pen(color, strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var brush = new SolidBrush(color);

        float cx = r.X + r.Width / 2f;
        float cy = r.Y + r.Height / 2f;

        switch (kind)
        {
            case VectorIconKind.DownloadArrow:
                g.DrawLine(pen, cx, r.Y + 1f, cx, r.Bottom - 1.5f);
                g.DrawLine(pen, cx - r.Width * 0.34f, cy + r.Height * 0.08f, cx, r.Bottom - 1.5f);
                g.DrawLine(pen, cx + r.Width * 0.34f, cy + r.Height * 0.08f, cx, r.Bottom - 1.5f);
                break;

            case VectorIconKind.Lock:
                float bodyW = r.Width * 0.78f;
                float bodyH = r.Height * 0.52f;
                float bodyX = cx - bodyW / 2f;
                float bodyY = r.Bottom - bodyH;
                g.DrawRectangle(pen, bodyX, bodyY, bodyW, bodyH);
                float shackleW = r.Width * 0.46f;
                g.DrawArc(pen, cx - shackleW / 2f, r.Y + 0.5f, shackleW, r.Height * 0.55f, 180, 180);
                break;

            case VectorIconKind.Close:
                float pad = r.Width * 0.18f;
                g.DrawLine(pen, r.X + pad, r.Y + pad, r.Right - pad, r.Bottom - pad);
                g.DrawLine(pen, r.Right - pad, r.Y + pad, r.X + pad, r.Bottom - pad);
                break;

            case VectorIconKind.Pause:
                float barW = Math.Max(1.8f, r.Width * 0.22f);
                float barH = r.Height * 0.76f;
                float barTop = cy - barH / 2f;
                g.FillRectangle(brush, cx - barW - r.Width * 0.10f, barTop, barW, barH);
                g.FillRectangle(brush, cx + r.Width * 0.10f, barTop, barW, barH);
                break;

            case VectorIconKind.Play:
                PointF[] tri =
                [
                    new PointF(r.X + r.Width * 0.24f, r.Y + r.Height * 0.14f),
                    new PointF(r.Right - r.Width * 0.14f, cy),
                    new PointF(r.X + r.Width * 0.24f, r.Bottom - r.Height * 0.14f)
                ];
                g.FillPolygon(brush, tri);
                break;

            case VectorIconKind.Retry:
                g.DrawArc(pen, r.X + 1f, r.Y + 1f, Math.Max(2f, r.Width - 2f), Math.Max(2f, r.Height - 2f), 35, 285);
                g.DrawLine(pen, r.Right - 1f, r.Y + 1f, r.Right - 1f, cy - 0.5f);
                g.DrawLine(pen, r.Right - 1f, cy - 0.5f, cx + 1f, cy - 0.5f);
                break;
        }
    }

    private static void DrawLittleTvIcon(Graphics g, Rectangle bounds, Color color, float strokeWidth)
    {
        float sx = bounds.Width / 24f;
        float sy = bounds.Height / 24f;
        PointF Pt(float x, float y) => new(bounds.X + x * sx, bounds.Y + y * sy);

        using var pen = new Pen(color, strokeWidth)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };

        var bodyRect = new RectangleF(bounds.X + 2.5f * sx, bounds.Y + 6.5f * sy, 19f * sx, 13.5f * sy);
        using var bodyPath = CreateRoundedRectPathF(bodyRect, 3.5f * sx);
        g.DrawPath(pen, bodyPath);

        g.DrawLine(pen, Pt(9f, 6.5f), Pt(5.5f, 2.2f));
        g.DrawLine(pen, Pt(15f, 6.5f), Pt(18.5f, 2.2f));
        g.DrawLine(pen, Pt(6.5f, 11.5f), Pt(9.8f, 13.5f));
        g.DrawLine(pen, Pt(17.5f, 11.5f), Pt(14.2f, 13.5f));
        g.DrawLine(pen, Pt(7.2f, 20f), Pt(7.2f, 21.6f));
        g.DrawLine(pen, Pt(16.8f, 20f), Pt(16.8f, 21.6f));
    }

    private static void DrawLinkChainIcon(Graphics g, Rectangle r, Color color, float strokeWidth)
    {
        float sx = r.Width / 14f;
        float sy = r.Height / 14f;
        using var pen = new Pen(color, strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(pen, r.X, r.Y + 3f * sy, Math.Max(2f, 8f * sx), Math.Max(2f, 8f * sy), 90, 180);
        g.DrawArc(pen, r.X + 6f * sx, r.Y + 3f * sy, Math.Max(2f, 8f * sx), Math.Max(2f, 8f * sy), -90, 180);
        g.DrawLine(pen, r.X + 4f * sx, r.Y + 7f * sy, r.X + 10f * sx, r.Y + 7f * sy);
    }

    private static GraphicsPath CreateRoundedRectPath(Rectangle r, float radius) =>
        CreateRoundedRectPathF(new RectangleF(r.X, r.Y, r.Width, r.Height), radius);

    private static GraphicsPath CreateRoundedRectPathF(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(Math.Min(r.Width, r.Height), radius * 2f);
        if (d <= 0.5f)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static string Truncate(string s, int maxChars) =>
        s.Length <= maxChars ? s : s[..maxChars] + "…";

    #endregion

    #region Mouse & Wheel Interaction

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _mousePos = e.Location;

        HitRegion? hit = FindTopHitRegion(e.Location);
        Cursor = hit?.Key == "input-well-focus"
            ? Cursors.IBeam
            : (hit is not null && hit.Key != "modal-backdrop" && hit.Key != "modal-card" ? Cursors.Hand : Cursors.Default);

        string? tip = hit?.Tooltip;
        if (tip != _lastHoveredTooltip)
        {
            _lastHoveredTooltip = tip;
            _toolTip.SetToolTip(this, tip ?? "");
        }

        string? newHoverKey = hit?.Key;
        if (newHoverKey != _hoveredHitKey)
        {
            _hoveredHitKey = newHoverKey;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _mousePos = new Point(-1, -1);
        if (_hoveredHitKey is not null)
        {
            _hoveredHitKey = null;
            Invalidate();
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left || _showAuthModal) return;

        for (int i = _taskRowDoubleClickRegions.Count - 1; i >= 0; i--)
        {
            var (bounds, item) = _taskRowDoubleClickRegions[i];
            if (bounds.Contains(e.Location))
            {
                if (item.IsCompleted) PlayTaskFile(item);
                else if (item.CanPauseOrResume) DownloadManager.Shared.TogglePauseResume(item);
                return;
            }
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            if (_showAuthModal)
            {
                CloseAuthModal();
                e.Handled = true;
            }
            else if (_showEasterEgg)
            {
                _showEasterEgg = false;
                Invalidate();
                e.Handled = true;
            }
        }
        else if (e.Control && e.KeyCode == Keys.V && !_showAuthModal && !_urlInputBox.Focused)
        {
            PasteAndResolve();
            e.Handled = true;
            e.SuppressKeyPress = true;
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            _mouseDown = true;
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        _mouseDown = false;

        HitRegion? hit = FindTopHitRegion(e.Location);
        if (hit?.Key != "input-well-focus" && _urlInputBox.Focused)
        {
            ActiveControl = null;
        }
        if (_showEasterEgg && hit?.Key != "easter-egg-dot")
        {
            _showEasterEgg = false;
        }
        hit?.OnClick();
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_maxQueueScroll > 0 && !_showAuthModal)
        {
            _queueScrollOffset = Math.Clamp(_queueScrollOffset - S(e.Delta / 2f), 0, _maxQueueScroll);
            Invalidate();
        }
    }

    private HitRegion? FindTopHitRegion(Point pt)
    {
        for (int i = _hitRegions.Count - 1; i >= 0; i--)
        {
            if (_hitRegions[i].Bounds.Contains(pt))
                return _hitRegions[i];
        }
        return null;
    }

    #endregion

    #region Actions: Input, Stream Resolution, Download, Auth

    private void UrlInputBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;
            _ = ResolveInputAsync();
        }
    }

    private void CookieInputBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;
            _ = ConfirmManualCookieAsync();
        }
    }

    private void TryInspectClipboardOnStartup()
    {
        string? raw = WineCompat.TryReadClipboardText();
        if (string.IsNullOrWhiteSpace(raw)) return;
        string clip = BiliAPIService.SanitizeRawInput(raw);
        if (string.IsNullOrEmpty(clip)) return;

        bool isBili = clip.Contains("bilibili.com/", StringComparison.OrdinalIgnoreCase) ||
                      clip.Contains("b23.tv/", StringComparison.OrdinalIgnoreCase) ||
                      clip.Contains("bili2233.cn/", StringComparison.OrdinalIgnoreCase) ||
                      BiliAPIService.ExtractBvid(clip) is not null;
        bool isYt = YouTubeAPIService.Shared.IsYouTubeInput(clip) &&
                    (clip.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                     clip.Contains("youtu.be", StringComparison.OrdinalIgnoreCase));

        if ((isBili || isYt) && string.IsNullOrWhiteSpace(_urlInputBox.Text))
        {
            _urlInputBox.Text = clip;
            SyncInputVisibility();
            _ = ResolveInputAsync();
        }
    }

    private void PasteAndResolve()
    {
        string? text = WineCompat.TryReadClipboardText();
        if (!string.IsNullOrWhiteSpace(text))
        {
            _urlInputBox.Text = BiliAPIService.SanitizeRawInput(text);
            SyncInputVisibility();
            _ = ResolveInputAsync();
        }
        else
        {
            _errorMessage = "剪贴板为空或未包含文本链接";
            Invalidate();
        }
    }

    private void ClearUrlInput()
    {
        _urlInputBox.Text = "";
        ActiveControl = null;
        SyncInputVisibility();
        _errorMessage = null;
        _resolvedVideo = null;
        _coverImage?.Dispose();
        _coverImage = null;
        _qualities.Clear();
        _selectedQuality = null;
        _selectedCids.Clear();
        Invalidate();
    }

    private async Task ResolveInputAsync()
    {
        string trimmed = BiliAPIService.SanitizeRawInput(_urlInputBox.Text);
        if (string.IsNullOrEmpty(trimmed) || _isResolving) return;

        _isResolving = true;
        _errorMessage = null;
        Invalidate();

        try
        {
            if (YouTubeAPIService.Shared.IsYouTubeInput(trimmed))
            {
                var (info, opts) = await YouTubeAPIService.Shared.ResolveVideoAndQualitiesAsync(trimmed);
                _resolvedVideo = info;
                _selectedCids.Clear();
                if (info.Pages.Count > 0) _selectedCids.Add(info.Pages[0].Cid);
                ApplyQualityOptions(opts);
                _ = LoadCoverImageAsync(info.CoverUrl);
            }
            else
            {
                var info = await BiliAPIService.Shared.ResolveVideoInfoAsync(trimmed, _sessdata);
                _resolvedVideo = info;
                _selectedCids.Clear();

                BiliPage? defaultPage = null;
                if (info.Pages.Count > 0)
                {
                    int idx = Math.Clamp(info.DefaultPageIndex, 0, info.Pages.Count - 1);
                    defaultPage = info.Pages[idx];
                    _selectedCids.Add(defaultPage.Cid);
                }

                if (defaultPage is not null)
                {
                    var opts = await BiliAPIService.Shared.FetchQualityOptionsAsync(
                        defaultPage.Bvid ?? info.Bvid,
                        defaultPage.Cid,
                        _sessdata,
                        defaultPage.EpId);
                    ApplyQualityOptions(opts);
                }
                _ = LoadCoverImageAsync(info.CoverUrl);
            }
        }
        catch (Exception ex)
        {
            _errorMessage = ex.Message;
        }
        finally
        {
            _isResolving = false;
            Invalidate();
        }
    }

    private static readonly HttpClient CoverHttp = WineCompat.CreateHttpClient(TimeSpan.FromSeconds(8), maxConnections: 4);

    private async Task LoadCoverImageAsync(string? url)
    {
        _coverImage?.Dispose();
        _coverImage = null;
        if (string.IsNullOrEmpty(url)) return;

        try
        {
            byte[] bytes = await CoverHttp.GetByteArrayAsync(url);
            using var ms = new MemoryStream(bytes);
            using var raw = Image.FromStream(ms);
            _coverImage = new Bitmap(raw);
            SafeInvalidate();
        }
        catch { }
    }

    private void ApplyQualityOptions(List<BiliQualityOption> opts)
    {
        _qualities = opts;
        if (_selectedQuality is not null)
        {
            var matched = opts.FirstOrDefault(o => !o.RequiresAuth && o.Qn == _selectedQuality.Qn && o.IsAudioOnly == _selectedQuality.IsAudioOnly);
            if (matched is not null)
            {
                _selectedQuality = matched;
                return;
            }
        }
        _selectedQuality = opts.FirstOrDefault(o => !o.RequiresAuth && !o.IsAudioOnly)
            ?? opts.FirstOrDefault(o => !o.RequiresAuth)
            ?? opts.FirstOrDefault();
    }

    private void OnQualityClicked(BiliQualityOption opt)
    {
        if (opt.RequiresAuth)
        {
            OpenAuthModal();
            return;
        }
        _selectedQuality = opt;
        Invalidate();
    }

    private async Task OnPageClickedAsync(BiliPage page)
    {
        if (_resolvedVideo is null) return;

        if (_selectedCids.Contains(page.Cid))
        {
            if (_selectedCids.Count > 1) _selectedCids.Remove(page.Cid);
        }
        else
        {
            _selectedCids.Add(page.Cid);
        }
        Invalidate();

        if (_selectedCids.Count == 1 && _resolvedVideo.Platform == VideoPlatform.Bilibili)
        {
            try
            {
                var opts = await BiliAPIService.Shared.FetchQualityOptionsAsync(
                    page.Bvid ?? _resolvedVideo.Bvid,
                    page.Cid,
                    _sessdata,
                    page.EpId);
                ApplyQualityOptions(opts);
                Invalidate();
            }
            catch { }
        }
    }

    private void ToggleAllPages()
    {
        if (_resolvedVideo is null || _resolvedVideo.Pages.Count <= 1) return;
        if (_selectedCids.Count == _resolvedVideo.Pages.Count)
        {
            _selectedCids.Clear();
            _selectedCids.Add(_resolvedVideo.Pages[0].Cid);
        }
        else
        {
            foreach (var p in _resolvedVideo.Pages)
                _selectedCids.Add(p.Cid);
        }
        Invalidate();
    }

    private async Task TriggerDownloadAsync()
    {
        if (_resolvedVideo is null || _selectedQuality is null || _selectedQuality.RequiresAuth) return;

        var info = _resolvedVideo;
        var chosenQuality = _selectedQuality;
        var pagesToDownload = info.Pages.Where(p => _selectedCids.Contains(p.Cid)).ToList();
        if (pagesToDownload.Count == 0 && info.Pages.Count > 0)
            pagesToDownload.Add(info.Pages[0]);

        long defaultCid = info.Pages[Math.Clamp(info.DefaultPageIndex, 0, info.Pages.Count - 1)].Cid;

        foreach (var page in pagesToDownload)
        {
            if (info.Platform == VideoPlatform.YouTube || (pagesToDownload.Count == 1 && page.Cid == defaultCid))
            {
                DownloadManager.Shared.Enqueue(info, page, chosenQuality);
            }
            else
            {
                try
                {
                    var pageOpts = await BiliAPIService.Shared.FetchQualityOptionsAsync(
                        page.Bvid ?? info.Bvid,
                        page.Cid,
                        _sessdata,
                        page.EpId);
                    var matched = pageOpts.FirstOrDefault(o => !o.RequiresAuth &&
                        (chosenQuality.IsAudioOnly ? o.IsAudioOnly : o.Qn == chosenQuality.Qn))
                        ?? pageOpts.FirstOrDefault(o => !o.RequiresAuth)
                        ?? chosenQuality;
                    DownloadManager.Shared.Enqueue(info, page, matched);
                }
                catch
                {
                    DownloadManager.Shared.Enqueue(info, page, chosenQuality);
                }
            }
        }
        Invalidate();
    }

    private void SelectDownloadFolder()
    {
        try
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "选择下载保存目录",
                SelectedPath = DownloadManager.Shared.DownloadDirectory,
                UseDescriptionForTitle = true
            };
            if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            {
                DownloadManager.Shared.DownloadDirectory = dlg.SelectedPath;
                Invalidate();
            }
        }
        catch (Exception ex)
        {
            _errorMessage = $"打开目录选择器失败：{ex.Message}";
            Invalidate();
        }
    }

    private void PlayTaskFile(DownloadTaskItem item)
    {
        if (string.IsNullOrEmpty(item.OutputFilePath) || !File.Exists(item.OutputFilePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = item.OutputFilePath, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _errorMessage = $"无法打开文件：{ex.Message}";
            Invalidate();
        }
    }

    private void RevealTaskFile(DownloadTaskItem item)
    {
        try
        {
            if (!string.IsNullOrEmpty(item.OutputFilePath) && File.Exists(item.OutputFilePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{item.OutputFilePath}\"",
                    UseShellExecute = true
                });
            }
            else if (Directory.Exists(item.DestinationDirectory))
            {
                Process.Start(new ProcessStartInfo { FileName = item.DestinationDirectory, UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            _errorMessage = $"无法打开目录：{ex.Message}";
            Invalidate();
        }
    }

    private async Task RefreshAccountStatusAsync()
    {
        if (string.IsNullOrWhiteSpace(_sessdata))
        {
            _accountInfo = null;
            Invalidate();
            return;
        }

        var res = await BiliAPIService.Shared.CheckAccountInfoAsync(_sessdata);
        if (res.Status == AccountCheckStatus.LoggedIn)
        {
            _accountInfo = res.Account;
        }
        else if (res.Status == AccountCheckStatus.LoggedOut)
        {
            _accountInfo = null;
            _sessdata = "";
            DownloadManager.SaveConfig("BiliSessdata", "");
        }
        Invalidate();
    }

    private void OpenAuthModal()
    {
        _showAuthModal = true;
        _showManualCookieMode = false;
        _cookieInputBox.Text = _sessdata;
        LayoutNativeInputs();

        if (_accountInfo is null)
            _ = StartQrLoginFlowAsync();

        Invalidate();
    }

    private void CloseAuthModal()
    {
        _qrPollCts?.Cancel();
        _qrPollCts = null;
        _showAuthModal = false;
        _showManualCookieMode = false;
        LayoutNativeInputs();
        Invalidate();
    }

    private async Task ConfirmManualCookieAsync()
    {
        _sessdata = _cookieInputBox.Text.Trim();
        DownloadManager.SaveConfig("BiliSessdata", _sessdata);
        WbiSigner.Shared.InvalidateCache();
        await RefreshAccountStatusAsync();
        CloseAuthModal();
        await RefreshCurrentBiliQualitiesAfterAuthChangeAsync();
    }

    private async Task LogoutAsync()
    {
        _sessdata = "";
        _accountInfo = null;
        DownloadManager.SaveConfig("BiliSessdata", "");
        WbiSigner.Shared.InvalidateCache();
        _showManualCookieMode = false;
        LayoutNativeInputs();
        _ = StartQrLoginFlowAsync();
        Invalidate();
        await RefreshCurrentBiliQualitiesAfterAuthChangeAsync();
    }

    private async Task StartQrLoginFlowAsync()
    {
        _qrPollCts?.Cancel();
        var cts = new CancellationTokenSource();
        _qrPollCts = cts;
        var ct = cts.Token;

        _qrBitmap?.Dispose();
        _qrBitmap = null;
        _qrStatusText = "正在生成登录二维码...";
        Invalidate();

        QrLoginSession session;
        try
        {
            session = await BiliAPIService.Shared.GenerateQrCodeAsync();
            if (ct.IsCancellationRequested) return;
            _qrBitmap = QrCodeGenerator.CreateQrBitmap(session.Url, S(220));
            _qrStatusText = "请使用哔哩哔哩客户端扫码登录";
            Invalidate();
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _qrStatusText = $"二维码加载失败：{ex.Message}";
                Invalidate();
            }
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1500, ct);
                var res = await BiliAPIService.Shared.PollQrCodeAsync(session.QrcodeKey);
                if (ct.IsCancellationRequested) return;

                switch (res.State)
                {
                    case QrPollState.Waiting:
                        break;
                    case QrPollState.Scanned:
                        _qrStatusText = "已扫码 · 请在手机端确认登录";
                        Invalidate();
                        break;
                    case QrPollState.Expired:
                        _qrStatusText = "二维码已过期，正在自动刷新...";
                        Invalidate();
                        _ = StartQrLoginFlowAsync();
                        return;
                    case QrPollState.Success:
                        if (!string.IsNullOrEmpty(res.Cookie))
                        {
                            _sessdata = res.Cookie;
                            DownloadManager.SaveConfig("BiliSessdata", _sessdata);
                            _qrStatusText = "登录成功，正在同步高画质权限...";
                            Invalidate();
                            await RefreshAccountStatusAsync();
                            CloseAuthModal();
                            await RefreshCurrentBiliQualitiesAfterAuthChangeAsync();
                        }
                        return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // Keep polling across transient network hiccups
            }
        }
    }

    private async Task RefreshCurrentBiliQualitiesAfterAuthChangeAsync()
    {
        if (_resolvedVideo is null || _resolvedVideo.Platform != VideoPlatform.Bilibili) return;
        long cid = _selectedCids.FirstOrDefault();
        var activePage = _resolvedVideo.Pages.FirstOrDefault(p => p.Cid == cid) ?? _resolvedVideo.Pages.FirstOrDefault();
        if (activePage is null) return;

        try
        {
            var opts = await BiliAPIService.Shared.FetchQualityOptionsAsync(
                activePage.Bvid ?? _resolvedVideo.Bvid,
                activePage.Cid,
                _sessdata,
                activePage.EpId);
            ApplyQualityOptions(opts);
            Invalidate();
        }
        catch { }
    }

    private static string FormatDuration(int seconds)
    {
        int m = seconds / 60;
        int s = seconds % 60;
        if (m >= 60) return $"{m / 60}:{m % 60:D2}:{s:D2}";
        return $"{m:D2}:{s:D2}";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _throttledRepaintTimer.Stop();
            _throttledRepaintTimer.Dispose();
            _qrPollCts?.Cancel();
            _qrBitmap?.Dispose();
            _coverImage?.Dispose();
            _toolTip.Dispose();
            _fontTitle?.Dispose();
            _fontBody?.Dispose();
            _fontBodyMedium?.Dispose();
            _fontSmall?.Dispose();
            _fontBadge?.Dispose();
            _fontInput?.Dispose();
            _privateFonts.Dispose();
        }
        base.Dispose(disposing);
    }

    #endregion
}
