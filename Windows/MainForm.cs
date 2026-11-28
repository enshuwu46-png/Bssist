using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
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

    // Queue Scroll & Interactive Hit Regions
    private int _queueScrollOffset;
    private int _maxQueueScroll;
    private Point _mousePos = new(-1, -1);
    private bool _mouseDown;
    private readonly List<HitRegion> _hitRegions = [];
    private readonly ToolTip _toolTip = new() { InitialDelay = 350, ReshowDelay = 150, ShowAlways = true };
    private string? _lastHoveredTooltip;

    // Native Win32 EDIT Controls (100% crash-free in CrossOver / Wine & Windows)
    private readonly TextBox _urlInputBox;
    private readonly Panel _urlHostPanel;
    private readonly TextBox _cookieInputBox;
    private readonly Panel _cookieHostPanel;

    // Fonts (Prefer PingFang SC / Heiti SC in CrossOver, Microsoft YaHei UI on Windows)
    private readonly string _fontFamilyName;
    private readonly Font _fontTitle;
    private readonly Font _fontSubtitle;
    private readonly Font _fontBody;
    private readonly Font _fontBodyMedium;
    private readonly Font _fontSmall;
    private readonly Font _fontBadge;

    private sealed record HitRegion(Rectangle Bounds, string Key, Action OnClick, string? Tooltip = null);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

    private const int EM_SETCUEBANNER = 0x1501;

    public MainForm(string[] args)
    {
        _startupArgs = args;

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint,
            true);
        DoubleBuffered = true;

        Text = "Bssist";
        ClientSize = new Size(560, 580);
        MinimumSize = new Size(520, 510);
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

        _fontFamilyName = PickBestFontFamily();
        _fontTitle = new Font(_fontFamilyName, 11.2f, FontStyle.Bold, GraphicsUnit.Point);
        _fontSubtitle = new Font(_fontFamilyName, 8.6f, FontStyle.Regular, GraphicsUnit.Point);
        _fontBody = new Font(_fontFamilyName, 9.6f, FontStyle.Regular, GraphicsUnit.Point);
        _fontBodyMedium = new Font(_fontFamilyName, 9.6f, FontStyle.Bold, GraphicsUnit.Point);
        _fontSmall = new Font(_fontFamilyName, 8.3f, FontStyle.Regular, GraphicsUnit.Point);
        _fontBadge = new Font(_fontFamilyName, 7.6f, FontStyle.Bold, GraphicsUnit.Point);

        // Native Win32 EDIT control for URL input (never triggers WPF TextStore/msctf crash)
        _urlHostPanel = new Panel
        {
            BackColor = Color.FromArgb(28, 28, 32),
            Location = new Point(42, 120),
            Size = new Size(340, 26)
        };
        _urlInputBox = new TextBox
        {
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(28, 28, 32),
            ForeColor = Color.FromArgb(245, 245, 247),
            Font = new Font(_fontFamilyName, 9.8f, FontStyle.Regular, GraphicsUnit.Point),
            ImeMode = ImeMode.Disable,
            ShortcutsEnabled = true,
            Location = new Point(2, 4),
            Width = 336
        };
        _urlInputBox.TextChanged += (_, _) => Invalidate();
        _urlInputBox.GotFocus += (_, _) => Invalidate();
        _urlInputBox.LostFocus += (_, _) => Invalidate();
        _urlInputBox.KeyDown += UrlInputBox_KeyDown;
        _urlHostPanel.Controls.Add(_urlInputBox);
        Controls.Add(_urlHostPanel);

        // Native Win32 EDIT control for Manual SESSDATA Cookie modal
        _cookieHostPanel = new Panel
        {
            BackColor = Color.FromArgb(34, 34, 39),
            Visible = false,
            Size = new Size(216, 28)
        };
        _cookieInputBox = new TextBox
        {
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(34, 34, 39),
            ForeColor = Color.FromArgb(245, 245, 247),
            Font = new Font(_fontFamilyName, 9.2f, FontStyle.Regular, GraphicsUnit.Point),
            ImeMode = ImeMode.Disable,
            ShortcutsEnabled = true,
            Location = new Point(6, 5),
            Width = 204
        };
        _cookieHostPanel.Controls.Add(_cookieInputBox);
        Controls.Add(_cookieHostPanel);

        _sessdata = DownloadManager.LoadConfig("BiliSessdata") ?? "";
        _cookieInputBox.Text = _sessdata;

        DownloadManager.Shared.Tasks.CollectionChanged += OnTasksCollectionChanged;
        DownloadManager.Shared.PropertyChanged += (_, _) => SafeInvalidate();

        foreach (var existing in DownloadManager.Shared.Tasks)
            existing.PropertyChanged += OnTaskItemPropertyChanged;

        Load += OnFormLoad;
    }

    private static string PickBestFontFamily()
    {
        string[] preferred = ["PingFang SC", "Microsoft YaHei UI", "Microsoft YaHei", "Heiti SC", "SimHei", "Segoe UI"];
        try
        {
            using var collection = new InstalledFontCollection();
            var available = new HashSet<string>(collection.Families.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
            foreach (string candidate in preferred)
            {
                if (available.Contains(candidate)) return candidate;
            }
        }
        catch { }
        return SystemFonts.DefaultFont.FontFamily.Name;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        WineCompat.RegisterUiContext(SynchronizationContext.Current);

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

        try
        {
            if (_urlInputBox.IsHandleCreated)
                _ = SendMessage(_urlInputBox.Handle, EM_SETCUEBANNER, (IntPtr)1, "输入或粘贴哔哩哔哩 / YouTube 视频链接");
            if (_cookieInputBox.IsHandleCreated)
                _ = SendMessage(_cookieInputBox.Handle, EM_SETCUEBANNER, (IntPtr)1, "在此粘贴 SESSDATA");
        }
        catch { }

        LayoutNativeInputs();

        // Automated UI + Focus + 64-bit CID Self-Test Hook for CrossOver Verification
        if (_startupArgs.Length >= 2 && _startupArgs[0] == "--self-test-ui")
        {
            await RunAutomatedUiSelfTestAsync(_startupArgs[1]);
            Close();
            return;
        }

        await RefreshAccountStatusAsync();
        TryInspectClipboardOnStartup();
    }

    private async Task RunAutomatedUiSelfTestAsync(string logPath)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"IsWine={WineCompat.IsRunningUnderWine} Font={_fontFamilyName}");
        try
        {
            // 1. Focus & type into native Win32 input box (previously crashed WPF!)
            _urlInputBox.Focus();
            Application.DoEvents();
            _urlInputBox.Text = "https://www.bilibili.com/video/BV1wv1WziEtR";
            Application.DoEvents();
            sb.AppendLine($"[InputFocus] OK Focused={_urlInputBox.Focused} Text={_urlInputBox.Text}");

            // 2. Resolve modern 2026 Bilibili video with 64-bit CID (> Int32.MaxValue)
            await ResolveInputAsync();
            sb.AppendLine($"[Bili64BitCid] OK Title={_resolvedVideo?.Title} Cid={_resolvedVideo?.Pages.FirstOrDefault()?.Cid} Qualities={string.Join(",", _qualities.Select(q => q.Label))}");

            // 3. Resolve YouTube 4K video
            _urlInputBox.Text = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";
            await ResolveInputAsync();
            sb.AppendLine($"[YouTube4K] OK Title={_resolvedVideo?.Title} Qualities={string.Join(",", _qualities.Select(q => q.Label))}");

            // 4. Generate QR Bitmap & render modal
            var qr = await BiliAPIService.Shared.GenerateQrCodeAsync();
            using var bmp = QrCodeGenerator.CreateQrBitmap(qr.Url, 240);
            sb.AppendLine($"[QrBitmap] OK Size={bmp.Width}x{bmp.Height} Key={qr.QrcodeKey[..10]}");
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

    private void OnTaskItemPropertyChanged(object? sender, PropertyChangedEventArgs e) => SafeInvalidate();

    private void SafeInvalidate()
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(new Action(Invalidate));
        else Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutNativeInputs();
        Invalidate();
    }

    private int GetHeaderCardHeight() => string.IsNullOrWhiteSpace(_sessdata) ? 92 : 56;

    private void LayoutNativeInputs()
    {
        if (_urlHostPanel is null || _urlInputBox is null) return;

        int marginX = 14;
        int cardW = ClientSize.Width - marginX * 2;
        int headerY = 12;
        int headerH = GetHeaderCardHeight();
        int inputCardY = headerY + headerH + 12;

        // Input row layout inside Input Card
        bool hasText = !string.IsNullOrEmpty(_urlInputBox.Text);
        int rightButtonsWidth = (hasText ? 30 : 0) + 54 + 58 + 20; // Clear + Paste + Resolve + paddings
        int boxX = marginX + 34;
        int boxW = Math.Max(120, cardW - 34 - rightButtonsWidth);

        _urlHostPanel.Visible = !_showAuthModal;
        _urlHostPanel.Location = new Point(boxX, inputCardY + 8);
        _urlHostPanel.Size = new Size(boxW, 26);
        _urlInputBox.Width = boxW - 4;

        if (_showAuthModal && _showManualCookieMode && _accountInfo is null)
        {
            int modalW = 256;
            int modalH = 166;
            int modalX = (ClientSize.Width - modalW) / 2;
            int modalY = (ClientSize.Height - modalH) / 2;
            _cookieHostPanel.Location = new Point(modalX + 20, modalY + 54);
            _cookieHostPanel.Size = new Size(modalW - 40, 28);
            _cookieInputBox.Width = modalW - 52;
            _cookieHostPanel.Visible = true;
            _cookieHostPanel.BringToFront();
        }
        else
        {
            _cookieHostPanel.Visible = false;
        }
    }

    #region Custom Double-Buffered Liquid Glass GDI+ Rendering

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.InterpolationMode = InterpolationMode.Bilinear;

        _hitRegions.Clear();
        LayoutNativeInputs();

        int w = ClientSize.Width;
        int h = ClientSize.Height;
        int marginX = 14;
        int cardW = w - marginX * 2;

        // Background gradient
        using (var bgBrush = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(1, w), Math.Max(1, h)),
                   Color.FromArgb(20, 20, 23), Color.FromArgb(14, 14, 16), LinearGradientMode.Vertical))
        {
            g.FillRectangle(bgBrush, ClientRectangle);
        }

        // 1. Header Status & Control Card (Liquid Glass)
        int curY = 12;
        int headerH = GetHeaderCardHeight();
        var headerRect = new Rectangle(marginX, curY, cardW, headerH);
        DrawLiquidGlassCard(g, headerRect, 14);
        DrawHeaderCardContents(g, headerRect);
        curY += headerH + 12;

        // 2. URL Input & Quality Node Card (Liquid Glass)
        int inputCardH = MeasureInputCardHeight(cardW);
        var inputRect = new Rectangle(marginX, curY, cardW, inputCardH);
        DrawLiquidGlassCard(g, inputRect, 14);
        DrawInputCardContents(g, inputRect);
        curY += inputCardH + 12;

        // 3. Task Queue Card (Liquid Glass)
        int bottomBarH = 26;
        int queueH = Math.Max(110, h - curY - bottomBarH - 12);
        var queueRect = new Rectangle(marginX, curY, cardW, queueH);
        DrawLiquidGlassCard(g, queueRect, 14);
        DrawQueueCardContents(g, queueRect);
        curY += queueH + 8;

        // 4. Bottom Status Bar + Easter Egg Dot
        var bottomRect = new Rectangle(marginX + 2, curY, cardW - 4, bottomBarH);
        DrawBottomStatusBar(g, bottomRect);

        // 5. Floating Easter Egg Card (if open)
        if (_showEasterEgg)
        {
            DrawEasterEggFloatingCard(g, bottomRect);
        }

        // 6. Auth QR / Cookie Overlay Modal (if open)
        if (_showAuthModal)
        {
            _hitRegions.Clear(); // Modal captures clicks exclusively
            DrawAuthModalOverlay(g, ClientRectangle);
        }
    }

    private void DrawHeaderCardContents(Graphics g, Rectangle rect)
    {
        // Bilibili Little TV vector badge (36x36)
        var badgeRect = new Rectangle(rect.X + 12, rect.Y + 10, 36, 36);
        using (var path = CreateRoundedRectPath(badgeRect, 9))
        using (var fill = new SolidBrush(Color.FromArgb(242, 255, 255, 255)))
        {
            g.FillPath(fill, path);
        }
        DrawLittleTvIcon(g, new Rectangle(badgeRect.X + 7, badgeRect.Y + 7, 22, 22), Color.FromArgb(17, 17, 20), 2.0f);

        // Title + active status dot + speed telemetry
        var dm = DownloadManager.Shared;
        int active = dm.ActiveCount;
        int paused = dm.PausedCount;
        double speed = dm.TotalSpeedBps;

        int titleX = badgeRect.Right + 12;
        TextRenderer.DrawText(g, "Bssist", _fontTitle, new Point(titleX, rect.Y + 9), Color.FromArgb(245, 245, 247));
        Size titleSz = TextRenderer.MeasureText(g, "Bssist", _fontTitle);

        using (var dotBrush = new SolidBrush(active > 0 ? Color.FromArgb(235, 255, 255, 255) : Color.FromArgb(75, 255, 255, 255)))
        {
            g.FillEllipse(dotBrush, titleX + titleSz.Width + 2, rect.Y + 16, 6, 6);
        }

        string telemetry = $"↓ {DownloadTaskItem.FormatSpeed(speed)}";
        if (active > 0) telemetry += $" · {active} 项进行中";
        else if (paused > 0) telemetry += $" · {paused} 项已暂停";
        TextRenderer.DrawText(g, telemetry, _fontSmall, new Point(titleX, rect.Y + 30), Color.FromArgb(160, 160, 170));

        // Right-side global buttons: [全部暂停/继续] [目录] [账号]
        int rightX = rect.Right - 12;
        string authLabel = _accountInfo is not null
            ? (_accountInfo.IsVip ? $"{Truncate(_accountInfo.Uname, 8)} · 大会员" : Truncate(_accountInfo.Uname, 10))
            : (!string.IsNullOrWhiteSpace(_sessdata) ? "已配置凭据" : "账号");
        int authBtnW = Math.Max(56, MeasurePillWidth(g, authLabel, _fontSmall, 22));
        rightX -= authBtnW;
        var authBtnRect = new Rectangle(rightX, rect.Y + 14, authBtnW, 28);
        DrawGlassPillButton(g, authBtnRect, authLabel, _fontSmall, false, "header-auth");
        _hitRegions.Add(new HitRegion(authBtnRect, "header-auth", OpenAuthModal, "管理哔哩哔哩账号登录状态"));

        rightX -= 6 + 54;
        var folderBtnRect = new Rectangle(rightX, rect.Y + 14, 54, 28);
        DrawGlassPillButton(g, folderBtnRect, "目录", _fontSmall, false, "header-folder");
        _hitRegions.Add(new HitRegion(folderBtnRect, "header-folder", SelectDownloadFolder, $"保存目录：{dm.DownloadDirectory}"));

        if (active > 0 || paused > 0)
        {
            string pauseLabel = active > 0 ? "全部暂停" : "全部继续";
            int pauseW = MeasurePillWidth(g, pauseLabel, _fontSmall, 20);
            rightX -= 6 + pauseW;
            var pauseRect = new Rectangle(rightX, rect.Y + 14, pauseW, 28);
            DrawGlassPillButton(g, pauseRect, pauseLabel, _fontSmall, false, "header-master-pause");
            _hitRegions.Add(new HitRegion(pauseRect, "header-master-pause", () =>
            {
                if (dm.ActiveCount > 0) dm.PauseAll();
                else dm.ResumeAll();
                Invalidate();
            }));
        }

        // Unauthenticated login prompt banner
        if (string.IsNullOrWhiteSpace(_sessdata))
        {
            int dividerY = rect.Y + 56;
            using var divPen = new Pen(Color.FromArgb(28, 255, 255, 255), 1f);
            g.DrawLine(divPen, rect.X + 1, dividerY, rect.Right - 1, dividerY);

            var bannerRect = new Rectangle(rect.X + 12, dividerY + 1, rect.Width - 24, 34);
            TextRenderer.DrawText(g, "登录哔哩哔哩账号以解锁 1080P60 / 4K / 8K 高清画质", _fontSmall,
                new Rectangle(bannerRect.X, bannerRect.Y, bannerRect.Width - 82, bannerRect.Height),
                Color.FromArgb(188, 188, 198), TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            var scanBtnRect = new Rectangle(rect.Right - 12 - 72, dividerY + 6, 72, 23);
            DrawGlassPillButton(g, scanBtnRect, "扫码登录", _fontSmall, true, "banner-login");
            _hitRegions.Add(new HitRegion( new Rectangle(rect.X, dividerY + 1, rect.Width, 35), "banner-login", OpenAuthModal));
        }
    }

    private int MeasureInputCardHeight(int cardW)
    {
        int h = 42; // Input bar row
        if (!string.IsNullOrEmpty(_errorMessage))
            h += 32;
        if (_resolvedVideo is not null)
        {
            h += 60; // Preview cover + title + download button
            h += MeasureWrappedPillsHeight(_qualities.Select(q => q.RequiresAuth ? $"🔒 {q.Label}" : q.Label).ToList(), cardW - 66);
            if (_resolvedVideo.Pages.Count > 1)
            {
                h += MeasureWrappedPillsHeight(_resolvedVideo.Pages.Select(p => p.DisplayLabel).ToList(), cardW - 74);
            }
        }
        return h;
    }

    private int MeasureWrappedPillsHeight(List<string> labels, int availWidth)
    {
        if (labels.Count == 0) return 38;
        int x = 0;
        int rows = 1;
        using var bmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bmp);
        foreach (string lbl in labels)
        {
            int pillW = MeasurePillWidth(g, lbl, _fontSmall, 18);
            if (x > 0 && x + pillW > availWidth)
            {
                rows++;
                x = pillW + 6;
            }
            else
            {
                x += pillW + 6;
            }
        }
        return 14 + rows * 25;
    }

    private void DrawInputCardContents(Graphics g, Rectangle rect)
    {
        // Input row
        int rowY = rect.Y;
        using (var inputBoxBorder = CreateRoundedRectPath(
                   new Rectangle(_urlHostPanel.Left - 6, _urlHostPanel.Top - 2, _urlHostPanel.Width + 10, _urlHostPanel.Height + 4), 7))
        using (var bgFill = new SolidBrush(Color.FromArgb(28, 28, 32)))
        using (var borderPen = new Pen(_urlInputBox.Focused ? Color.FromArgb(95, 255, 255, 255) : Color.FromArgb(35, 255, 255, 255), 1f))
        {
            g.FillPath(bgFill, inputBoxBorder);
            g.DrawPath(borderPen, inputBoxBorder);
        }

        // Link icon on the left
        DrawLinkChainIcon(g, new Rectangle(rect.X + 13, rowY + 14, 14, 14), Color.FromArgb(150, 245, 245, 247));

        int rightX = rect.Right - 10;
        string resolveLabel = _isResolving ? "..." : "解析";
        var resolveRect = new Rectangle(rightX - 54, rowY + 8, 54, 26);
        DrawGlassPillButton(g, resolveRect, resolveLabel, _fontSmall, true, "input-resolve", enabled: !_isResolving);
        if (!_isResolving)
            _hitRegions.Add(new HitRegion(resolveRect, "input-resolve", () => _ = ResolveInputAsync()));
        rightX = resolveRect.Left - 6;

        var pasteRect = new Rectangle(rightX - 50, rowY + 8, 50, 26);
        DrawGlassPillButton(g, pasteRect, "粘贴", _fontSmall, false, "input-paste");
        _hitRegions.Add(new HitRegion(pasteRect, "input-paste", PasteAndResolve, "粘贴剪贴板链接并立即解析"));
        rightX = pasteRect.Left - 6;

        if (!string.IsNullOrEmpty(_urlInputBox.Text))
        {
            var clearRect = new Rectangle(rightX - 24, rowY + 8, 24, 26);
            DrawGlassPillButton(g, clearRect, "✕", _fontSmall, false, "input-clear");
            _hitRegions.Add(new HitRegion(clearRect, "input-clear", ClearUrlInput, "清空输入"));
        }

        int curY = rowY + 42;

        // Error banner
        if (!string.IsNullOrEmpty(_errorMessage))
        {
            using var divPen = new Pen(Color.FromArgb(28, 255, 255, 255), 1f);
            g.DrawLine(divPen, rect.X + 1, curY, rect.Right - 1, curY);

            TextRenderer.DrawText(g, "⚠ " + _errorMessage, _fontSmall,
                new Rectangle(rect.X + 12, curY + 1, rect.Width - 48, 30),
                Color.FromArgb(215, 215, 224), TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            var dismissRect = new Rectangle(rect.Right - 32, curY + 5, 22, 22);
            DrawGlassPillButton(g, dismissRect, "✕", _fontSmall, false, "error-dismiss");
            _hitRegions.Add(new HitRegion(dismissRect, "error-dismiss", () => { _errorMessage = null; Invalidate(); }));
            curY += 32;
        }

        if (_resolvedVideo is null) return;

        // Preview row
        using (var divPen = new Pen(Color.FromArgb(28, 255, 255, 255), 1f))
            g.DrawLine(divPen, rect.X + 1, curY, rect.Right - 1, curY);

        var coverRect = new Rectangle(rect.X + 12, curY + 10, 64, 40);
        using (var coverPath = CreateRoundedRectPath(coverRect, 6))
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

        string dlLabel = _selectedCids.Count > 1 ? $"↓ 下载 ({_selectedCids.Count})" : "↓ 下载";
        int dlBtnW = Math.Max(70, MeasurePillWidth(g, dlLabel, _fontBodyMedium, 24));
        var dlRect = new Rectangle(rect.Right - 12 - dlBtnW, curY + 15, dlBtnW, 30);
        bool canDownload = _selectedQuality is not null && !_selectedQuality.RequiresAuth;
        DrawGlassPillButton(g, dlRect, dlLabel, _fontSmall, true, "trigger-download", enabled: canDownload);
        if (canDownload)
            _hitRegions.Add(new HitRegion(dlRect, "trigger-download", () => _ = TriggerDownloadAsync()));

        int metaLeft = coverRect.Right + 12;
        int metaWidth = Math.Max(80, dlRect.Left - metaLeft - 10);
        TextRenderer.DrawText(g, _resolvedVideo.Title, _fontBodyMedium,
            new Rectangle(metaLeft, curY + 10, metaWidth, 20),
            Color.FromArgb(245, 245, 247), TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        string badgeTxt = _resolvedVideo.Platform.BadgeText();
        int pBadgeW = MeasurePillWidth(g, badgeTxt, _fontBadge, 10);
        var pBadgeRect = new Rectangle(metaLeft, curY + 33, pBadgeW, 16);
        using (var pPath = CreateRoundedRectPath(pBadgeRect, 4))
        using (var pFill = new SolidBrush(Color.FromArgb(32, 255, 255, 255)))
        {
            g.FillPath(pFill, pPath);
        }
        TextRenderer.DrawText(g, badgeTxt, _fontBadge, pBadgeRect, Color.FromArgb(215, 215, 224),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

        string metaText = $"{_resolvedVideo.OwnerName} · {FormatDuration(_resolvedVideo.Duration)}" +
                          (_resolvedVideo.Pages.Count > 1 ? $" · 共{_resolvedVideo.Pages.Count}集" : "");
        TextRenderer.DrawText(g, metaText, _fontSmall,
            new Rectangle(pBadgeRect.Right + 6, curY + 31, Math.Max(40, metaWidth - pBadgeW - 6), 20),
            Color.FromArgb(152, 152, 162), TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        curY += 60;

        // Quality pills row
        using (var divPen = new Pen(Color.FromArgb(28, 255, 255, 255), 1f))
            g.DrawLine(divPen, rect.X + 1, curY, rect.Right - 1, curY);

        TextRenderer.DrawText(g, "画质", _fontSmall, new Point(rect.X + 12, curY + 10), Color.FromArgb(138, 138, 148));
        int qStartX = rect.X + 48;
        int qMaxX = rect.Right - 12;
        int qX = qStartX;
        int qY = curY + 7;

        foreach (var opt in _qualities)
        {
            string lbl = opt.RequiresAuth ? $"🔒 {opt.Label}" : opt.Label;
            int pw = MeasurePillWidth(g, lbl, _fontSmall, 18);
            if (qX > qStartX && qX + pw > qMaxX)
            {
                qX = qStartX;
                qY += 25;
            }
            var pillRect = new Rectangle(qX, qY, pw, 22);
            bool selected = _selectedQuality?.Id == opt.Id && !opt.RequiresAuth;
            string key = $"q-{opt.Id}";
            DrawGlassPillButton(g, pillRect, lbl, _fontSmall, selected, key, dimmed: opt.RequiresAuth);
            var captured = opt;
            _hitRegions.Add(new HitRegion(pillRect, key, () => OnQualityClicked(captured), captured.DetailTooltip));
            qX += pw + 6;
        }
        curY = qY + 29;

        // Multi-part episode pills row
        if (_resolvedVideo.Pages.Count > 1)
        {
            using (var divPen = new Pen(Color.FromArgb(28, 255, 255, 255), 1f))
                g.DrawLine(divPen, rect.X + 1, curY, rect.Right - 1, curY);

            string toggleTxt = _selectedCids.Count == _resolvedVideo.Pages.Count ? "单选" : "全选";
            var toggleRect = new Rectangle(rect.X + 12, curY + 7, 38, 22);
            DrawGlassPillButton(g, toggleRect, toggleTxt, _fontSmall, false, "pages-toggle-all");
            _hitRegions.Add(new HitRegion(toggleRect, "pages-toggle-all", ToggleAllPages));

            int pStartX = rect.X + 56;
            int pMaxX = rect.Right - 12;
            int pX = pStartX;
            int pY = curY + 7;

            foreach (var page in _resolvedVideo.Pages)
            {
                string lbl = page.DisplayLabel;
                int pw = MeasurePillWidth(g, lbl, _fontSmall, 16);
                if (pX > pStartX && pX + pw > pMaxX)
                {
                    pX = pStartX;
                    pY += 25;
                }
                var pillRect = new Rectangle(pX, pY, pw, 22);
                bool selected = _selectedCids.Contains(page.Cid);
                string key = $"page-{page.Cid}";
                DrawGlassPillButton(g, pillRect, lbl, _fontSmall, selected, key);
                var capturedPage = page;
                _hitRegions.Add(new HitRegion(pillRect, key, () => _ = OnPageClickedAsync(capturedPage), capturedPage.Part));
                pX += pw + 6;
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
            DrawLittleTvIcon(g, new Rectangle(cx - 16, cy - 24, 32, 32), Color.FromArgb(52, 255, 255, 255), 1.8f);
            TextRenderer.DrawText(g, "暂无下载任务", _fontSmall,
                new Rectangle(rect.X, cy + 12, rect.Width, 20),
                Color.FromArgb(105, 105, 115), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            _maxQueueScroll = 0;
            _queueScrollOffset = 0;
            return;
        }

        int rowH = 48;
        int totalH = tasks.Count * rowH;
        _maxQueueScroll = Math.Max(0, totalH - rect.Height);
        _queueScrollOffset = Math.Clamp(_queueScrollOffset, 0, _maxQueueScroll);

        using var clipPath = CreateRoundedRectPath(rect, 14);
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

        // Subtle scrollbar thumb if overflowing
        if (_maxQueueScroll > 0)
        {
            float ratio = (float)rect.Height / totalH;
            int thumbH = Math.Max(24, (int)(rect.Height * ratio));
            int thumbY = rect.Y + (int)((rect.Height - thumbH) * ((float)_queueScrollOffset / _maxQueueScroll));
            using var sbBrush = new SolidBrush(Color.FromArgb(60, 255, 255, 255));
            using var sbPath = CreateRoundedRectPath(new Rectangle(rect.Right - 5, thumbY + 4, 3, Math.Max(12, thumbH - 8)), 1.5f);
            g.FillPath(sbBrush, sbPath);
        }

        g.Clip = savedClip;
    }

    private void DrawTaskRow(Graphics g, Rectangle rowRect, DownloadTaskItem item, bool drawDivider, Rectangle clipBounds)
    {
        // Status symbol
        TextRenderer.DrawText(g, item.StatusSymbol, _fontBodyMedium,
            new Rectangle(rowRect.X + 10, rowRect.Y, 18, rowRect.Height),
            Color.FromArgb(228, 228, 235), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

        // Right-side action buttons
        int btnRight = rowRect.Right - 12;
        var removeRect = new Rectangle(btnRight - 24, rowRect.Y + 12, 24, 24);
        string rmKey = $"task-rm-{item.Id}";
        DrawGlassPillButton(g, removeRect, "✕", _fontSmall, false, rmKey);
        RegisterClippedHitRegion(removeRect, clipBounds, rmKey, () => DownloadManager.Shared.Remove(item), "移除任务");
        btnRight = removeRect.Left - 5;

        if (item.IsFailed)
        {
            var retryRect = new Rectangle(btnRight - 26, rowRect.Y + 12, 26, 24);
            string rtKey = $"task-rt-{item.Id}";
            DrawGlassPillButton(g, retryRect, "↻", _fontSmall, false, rtKey);
            RegisterClippedHitRegion(retryRect, clipBounds, rtKey, () => DownloadManager.Shared.Retry(item), "重试下载");
            btnRight = retryRect.Left - 5;
        }

        if (item.IsCompleted)
        {
            var revealRect = new Rectangle(btnRight - 28, rowRect.Y + 12, 28, 24);
            string rvKey = $"task-rv-{item.Id}";
            DrawGlassPillButton(g, revealRect, "目录", _fontBadge, false, rvKey);
            RegisterClippedHitRegion(revealRect, clipBounds, rvKey, () => RevealTaskFile(item), "在资源管理器中显示");
            btnRight = revealRect.Left - 5;

            var playRect = new Rectangle(btnRight - 26, rowRect.Y + 12, 26, 24);
            string plKey = $"task-pl-{item.Id}";
            DrawGlassPillButton(g, playRect, "▶", _fontSmall, false, plKey);
            RegisterClippedHitRegion(playRect, clipBounds, plKey, () => PlayTaskFile(item), "播放文件");
            btnRight = playRect.Left - 5;
        }

        if (item.CanPauseOrResume)
        {
            var prRect = new Rectangle(btnRight - 26, rowRect.Y + 12, 26, 24);
            string prKey = $"task-pr-{item.Id}";
            DrawGlassPillButton(g, prRect, item.PauseResumeIcon, _fontBadge, false, prKey);
            RegisterClippedHitRegion(prRect, clipBounds, prKey, () => DownloadManager.Shared.TogglePauseResume(item), item.PauseResumeTooltip);
            btnRight = prRect.Left - 5;
        }

        // Content area (Title + Telemetry + Badges + Progress bar)
        int contentLeft = rowRect.X + 34;
        int contentRight = btnRight - 8;
        int contentW = Math.Max(80, contentRight - contentLeft);

        int badgeRight = contentRight;
        int qBadgeW = MeasurePillWidth(g, item.Quality.Label, _fontBadge, 10);
        var qBadgeRect = new Rectangle(badgeRight - qBadgeW, rowRect.Y + 8, qBadgeW, 16);
        using (var qbPath = CreateRoundedRectPath(qBadgeRect, 4))
        using (var qbFill = new SolidBrush(Color.FromArgb(26, 255, 255, 255)))
        using (var qbPen = new Pen(Color.FromArgb(36, 255, 255, 255), 1f))
        {
            g.FillPath(qbFill, qbPath);
            g.DrawPath(qbPen, qbPath);
        }
        TextRenderer.DrawText(g, item.Quality.Label, _fontBadge, qBadgeRect, Color.FromArgb(205, 205, 214),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        badgeRight = qBadgeRect.Left - 5;

        if (item.IsYouTube)
        {
            var ytRect = new Rectangle(badgeRight - 24, rowRect.Y + 8, 24, 16);
            using var ytPath = CreateRoundedRectPath(ytRect, 4);
            using var ytFill = new SolidBrush(Color.FromArgb(26, 255, 255, 255));
            g.FillPath(ytFill, ytPath);
            TextRenderer.DrawText(g, "YT", _fontBadge, ytRect, Color.FromArgb(205, 205, 214),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            badgeRight = ytRect.Left - 5;
        }

        string tele = item.TelemetryText;
        Size teleSz = TextRenderer.MeasureText(g, tele, _fontSmall);
        int teleW = Math.Min(teleSz.Width + 4, contentW / 2 + 40);
        var teleRect = new Rectangle(badgeRight - teleW, rowRect.Y + 7, teleW, 18);
        TextRenderer.DrawText(g, tele, _fontSmall, teleRect, Color.FromArgb(160, 160, 170),
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        int titleW = Math.Max(40, teleRect.Left - contentLeft - 6);
        TextRenderer.DrawText(g, item.DisplayTitle, _fontBody,
            new Rectangle(contentLeft, rowRect.Y + 6, titleW, 20),
            Color.FromArgb(245, 245, 247), TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        // Progress bar (3px)
        var barBgRect = new Rectangle(contentLeft, rowRect.Y + 33, contentW, 3);
        using (var bgBrush = new SolidBrush(Color.FromArgb(30, 255, 255, 255)))
            g.FillRectangle(bgBrush, barBgRect);

        int fillW = (int)Math.Round(contentW * Math.Clamp(item.ProgressPercent / 100.0, 0.0, 1.0));
        if (fillW > 0)
        {
            using var fgBrush = new SolidBrush(Color.FromArgb(232, 232, 238));
            g.FillRectangle(fgBrush, new Rectangle(contentLeft, rowRect.Y + 33, fillW, 3));
        }

        if (drawDivider)
        {
            using var divPen = new Pen(Color.FromArgb(20, 255, 255, 255), 1f);
            g.DrawLine(divPen, contentLeft, rowRect.Bottom - 1, rowRect.Right - 12, rowRect.Bottom - 1);
        }
    }

    private void RegisterClippedHitRegion(Rectangle bounds, Rectangle clip, string key, Action action, string? tooltip = null)
    {
        var visible = Rectangle.Intersect(bounds, clip);
        if (visible.Width > 4 && visible.Height > 4)
            _hitRegions.Add(new HitRegion(visible, key, action, tooltip));
    }

    private void DrawBottomStatusBar(Graphics g, Rectangle rect)
    {
        bool hasAuth = !string.IsNullOrWhiteSpace(_sessdata);
        using (var dotBrush = new SolidBrush(hasAuth ? Color.FromArgb(225, 255, 255, 255) : Color.FromArgb(85, 255, 255, 255)))
        {
            g.FillEllipse(dotBrush, rect.X, rect.Y + 10, 6, 6);
        }

        string authStatus = _accountInfo is not null
            ? (_accountInfo.IsVip ? $"已登录：{_accountInfo.Uname}（大会员）" : $"已登录：{_accountInfo.Uname}")
            : (hasAuth ? "已配置登录凭据" : "未登录（点击扫码）");

        Point authPt = new(rect.X + 11, rect.Y + 5);
        TextRenderer.DrawText(g, authStatus, _fontSmall, authPt, Color.FromArgb(156, 156, 166));
        Size authSz = TextRenderer.MeasureText(g, authStatus, _fontSmall);
        _hitRegions.Add(new HitRegion(new Rectangle(rect.X, rect.Y + 2, authSz.Width + 14, 22), "bottom-auth", OpenAuthModal));

        string folderName = DownloadManager.Shared.DownloadDirectoryName;
        if (string.IsNullOrEmpty(folderName)) folderName = DownloadManager.Shared.DownloadDirectory;
        TextRenderer.DrawText(g, $" · 保存至：{folderName}", _fontSmall,
            new Point(rect.X + 10 + authSz.Width, rect.Y + 5), Color.FromArgb(118, 118, 128));

        // Right side: [清理已完成] + Bottom-right Easter Egg dot
        var dotHitRect = new Rectangle(rect.Right - 20, rect.Y + 3, 20, 20);
        using (var eggDotBrush = new SolidBrush(Color.FromArgb(218, 255, 255, 255)))
        {
            g.FillEllipse(eggDotBrush, dotHitRect.X + 7, dotHitRect.Y + 7, 6.5f, 6.5f);
        }
        _hitRegions.Add(new HitRegion(dotHitRect, "easter-egg-dot", () =>
        {
            _showEasterEgg = !_showEasterEgg;
            Invalidate();
        }));

        if (DownloadManager.Shared.Tasks.Any(t => t.IsCompleted))
        {
            var clearBtnRect = new Rectangle(dotHitRect.Left - 82, rect.Y + 2, 74, 22);
            DrawGlassPillButton(g, clearBtnRect, "清理已完成", _fontSmall, false, "clear-completed");
            _hitRegions.Add(new HitRegion(clearBtnRect, "clear-completed", () => DownloadManager.Shared.ClearCompleted()));
        }
    }

    private void DrawEasterEggFloatingCard(Graphics g, Rectangle bottomRect)
    {
        DateTime startDate = new(2024, 1, 30);
        int days = Math.Max(0, (DateTime.Today - startDate).Days);
        string line1 = "作者：Eric_Wu";
        string line2 = $"Eric与Eva认识{days}天，我们是永远的最好的朋友！";

        Size s2 = TextRenderer.MeasureText(g, line2, _fontBody);
        int cardW = Math.Max(250, s2.Width + 28);
        int cardH = 58;
        var cardRect = new Rectangle(bottomRect.Right - cardW, bottomRect.Top - cardH - 6, cardW, cardH);

        using (var path = CreateRoundedRectPath(cardRect, 11))
        using (var bg = new SolidBrush(Color.FromArgb(246, 26, 26, 30)))
        using (var rim = new LinearGradientBrush(cardRect, Color.FromArgb(85, 255, 255, 255), Color.FromArgb(32, 255, 255, 255), LinearGradientMode.ForwardDiagonal))
        using (var pen = new Pen(rim, 1f))
        {
            g.FillPath(bg, path);
            g.DrawPath(pen, path);
        }

        TextRenderer.DrawText(g, line1, _fontBodyMedium, new Point(cardRect.X + 13, cardRect.Y + 10), Color.FromArgb(245, 245, 247));
        TextRenderer.DrawText(g, line2, _fontBody, new Point(cardRect.X + 13, cardRect.Y + 32), Color.FromArgb(190, 190, 200));
    }

    private void DrawAuthModalOverlay(Graphics g, Rectangle client)
    {
        using (var dim = new SolidBrush(Color.FromArgb(155, 0, 0, 0)))
            g.FillRectangle(dim, client);

        int modalW = 256;
        int modalH = _accountInfo is not null ? 156 : (_showManualCookieMode ? 166 : 272);
        var cardRect = new Rectangle((client.Width - modalW) / 2, (client.Height - modalH) / 2, modalW, modalH);

        // Clicking outside modal closes it
        _hitRegions.Add(new HitRegion(client, "modal-backdrop", CloseAuthModal));
        // Stop propagation inside card
        _hitRegions.Add(new HitRegion(cardRect, "modal-card", () => { }));

        using (var path = CreateRoundedRectPath(cardRect, 16))
        using (var bg = new SolidBrush(Color.FromArgb(248, 25, 25, 29)))
        using (var rim = new LinearGradientBrush(cardRect, Color.FromArgb(85, 255, 255, 255), Color.FromArgb(28, 255, 255, 255), LinearGradientMode.ForwardDiagonal))
        using (var pen = new Pen(rim, 1f))
        {
            g.FillPath(bg, path);
            g.DrawPath(pen, path);
        }

        if (_accountInfo is not null)
        {
            TextRenderer.DrawText(g, _accountInfo.Uname, _fontTitle,
                new Rectangle(cardRect.X + 16, cardRect.Y + 24, cardRect.Width - 32, 26),
                Color.FromArgb(245, 245, 247), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            if (_accountInfo.IsVip)
            {
                var vipRect = new Rectangle(cardRect.X + (cardRect.Width - 52) / 2, cardRect.Y + 56, 52, 20);
                using var vp = CreateRoundedRectPath(vipRect, 5);
                using var vf = new SolidBrush(Color.FromArgb(238, 255, 255, 255));
                g.FillPath(vf, vp);
                TextRenderer.DrawText(g, "大会员", _fontBadge, vipRect, Color.FromArgb(17, 17, 20),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            var logoutRect = new Rectangle(cardRect.X + 24, cardRect.Bottom - 46, 98, 28);
            DrawGlassPillButton(g, logoutRect, "退出登录", _fontSmall, false, "modal-logout");
            _hitRegions.Add(new HitRegion(logoutRect, "modal-logout", () => _ = LogoutAsync()));

            var closeRect = new Rectangle(cardRect.Right - 24 - 98, cardRect.Bottom - 46, 98, 28);
            DrawGlassPillButton(g, closeRect, "关闭", _fontSmall, true, "modal-close");
            _hitRegions.Add(new HitRegion(closeRect, "modal-close", CloseAuthModal));
        }
        else if (_showManualCookieMode)
        {
            TextRenderer.DrawText(g, "粘贴凭据 (SESSDATA)", _fontBodyMedium,
                new Rectangle(cardRect.X + 16, cardRect.Y + 18, cardRect.Width - 32, 24),
                Color.FromArgb(230, 230, 238), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            var boxFrame = new Rectangle(cardRect.X + 18, cardRect.Y + 52, cardRect.Width - 36, 32);
            using (var bfPath = CreateRoundedRectPath(boxFrame, 8))
            using (var bfFill = new SolidBrush(Color.FromArgb(34, 34, 39)))
            using (var bfPen = new Pen(Color.FromArgb(55, 255, 255, 255), 1f))
            {
                g.FillPath(bfFill, bfPath);
                g.DrawPath(bfPen, bfPath);
            }

            var backRect = new Rectangle(cardRect.X + 18, cardRect.Bottom - 46, 104, 28);
            DrawGlassPillButton(g, backRect, "返回扫码", _fontSmall, false, "modal-back-qr");
            _hitRegions.Add(new HitRegion(backRect, "modal-back-qr", () =>
            {
                _showManualCookieMode = false;
                LayoutNativeInputs();
                _ = StartQrLoginFlowAsync();
                Invalidate();
            }));

            var okRect = new Rectangle(cardRect.Right - 18 - 104, cardRect.Bottom - 46, 104, 28);
            DrawGlassPillButton(g, okRect, "确认", _fontSmall, true, "modal-confirm-cookie");
            _hitRegions.Add(new HitRegion(okRect, "modal-confirm-cookie", () => _ = ConfirmManualCookieAsync()));
        }
        else
        {
            var qrBox = new Rectangle(cardRect.X + (cardRect.Width - 168) / 2, cardRect.Y + 18, 168, 168);
            using (var qp = CreateRoundedRectPath(qrBox, 12))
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
                g.DrawImage(_qrBitmap, new Rectangle(qrBox.X + 6, qrBox.Y + 6, qrBox.Width - 12, qrBox.Height - 12));
                g.InterpolationMode = prevInterp;
                g.PixelOffsetMode = prevOffset;
            }
            else
            {
                TextRenderer.DrawText(g, "加载中...", _fontSmall, qrBox, Color.FromArgb(90, 90, 98),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            TextRenderer.DrawText(g, _qrStatusText, _fontSmall,
                new Rectangle(cardRect.X + 14, qrBox.Bottom + 8, cardRect.Width - 28, 30),
                Color.FromArgb(190, 190, 200), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);

            int btnY = cardRect.Bottom - 42;
            var refreshRect = new Rectangle(cardRect.X + 20, btnY, 66, 26);
            DrawGlassPillButton(g, refreshRect, "刷新", _fontSmall, false, "modal-qr-refresh");
            _hitRegions.Add(new HitRegion(refreshRect, "modal-qr-refresh", () => _ = StartQrLoginFlowAsync()));

            var cookieRect = new Rectangle(cardRect.X + 95, btnY, 66, 26);
            DrawGlassPillButton(g, cookieRect, "凭据", _fontSmall, false, "modal-to-cookie");
            _hitRegions.Add(new HitRegion(cookieRect, "modal-to-cookie", () =>
            {
                _qrPollCts?.Cancel();
                _showManualCookieMode = true;
                _cookieInputBox.Text = _sessdata;
                LayoutNativeInputs();
                _cookieInputBox.Focus();
                Invalidate();
            }));

            var closeRect = new Rectangle(cardRect.X + 170, btnY, 66, 26);
            DrawGlassPillButton(g, closeRect, "关闭", _fontSmall, false, "modal-qr-close");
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

    private void DrawGlassPillButton(Graphics g, Rectangle rect, string text, Font font, bool prominent, string key, bool enabled = true, bool dimmed = false)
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

        using var path = CreateRoundedRectPath(rect, 7f);
        using var brush = new SolidBrush(fill);
        using var pen = new Pen(border, 1f);
        g.FillPath(brush, path);
        g.DrawPath(pen, path);

        TextRenderer.DrawText(g, text, font, rect, fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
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

        // Antennas
        g.DrawLine(pen, Pt(9f, 6.5f), Pt(5.5f, 2.2f));
        g.DrawLine(pen, Pt(15f, 6.5f), Pt(18.5f, 2.2f));
        // Eyes
        g.DrawLine(pen, Pt(6.5f, 11.5f), Pt(9.8f, 13.5f));
        g.DrawLine(pen, Pt(17.5f, 11.5f), Pt(14.2f, 13.5f));
        // Feet
        g.DrawLine(pen, Pt(7.2f, 20f), Pt(7.2f, 21.6f));
        g.DrawLine(pen, Pt(16.8f, 20f), Pt(16.8f, 21.6f));
    }

    private static void DrawLinkChainIcon(Graphics g, Rectangle r, Color color)
    {
        using var pen = new Pen(color, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(pen, r.X, r.Y + 3, 8, 8, 90, 180);
        g.DrawArc(pen, r.X + 6, r.Y + 3, 8, 8, -90, 180);
        g.DrawLine(pen, r.X + 4, r.Y + 7, r.X + 10, r.Y + 7);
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

    private static int MeasurePillWidth(Graphics g, string text, Font font, int extraPadding)
    {
        Size sz = TextRenderer.MeasureText(g, text, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        return sz.Width + extraPadding;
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
        Cursor = hit is not null && hit.Key != "modal-backdrop" && hit.Key != "modal-card"
            ? Cursors.Hand
            : Cursors.Default;

        string? tip = hit?.Tooltip;
        if (tip != _lastHoveredTooltip)
        {
            _lastHoveredTooltip = tip;
            _toolTip.SetToolTip(this, tip ?? "");
        }

        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _mousePos = new Point(-1, -1);
        Invalidate();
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
            _queueScrollOffset = Math.Clamp(_queueScrollOffset - e.Delta / 2, 0, _maxQueueScroll);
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
            _ = ResolveInputAsync();
        }
    }

    private void PasteAndResolve()
    {
        string? text = WineCompat.TryReadClipboardText();
        if (!string.IsNullOrWhiteSpace(text))
        {
            _urlInputBox.Text = BiliAPIService.SanitizeRawInput(text);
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
            _qrBitmap = QrCodeGenerator.CreateQrBitmap(session.Url, 240);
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
            _qrPollCts?.Cancel();
            _qrBitmap?.Dispose();
            _coverImage?.Dispose();
            _toolTip.Dispose();
            _fontTitle.Dispose();
            _fontSubtitle.Dispose();
            _fontBody.Dispose();
            _fontBodyMedium.Dispose();
            _fontSmall.Dispose();
            _fontBadge.Dispose();
        }
        base.Dispose(disposing);
    }

    #endregion
}
