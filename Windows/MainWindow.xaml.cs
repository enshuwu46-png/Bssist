using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Bssist.Models;
using Bssist.Services;
using Microsoft.Win32;

namespace Bssist;

public partial class MainWindow : Window
{
    private string _sessdata = "";
    private BiliAccountInfo? _accountInfo;
    private BiliVideoInfo? _resolvedVideo;
    private List<BiliQualityOption> _qualities = [];
    private BiliQualityOption? _selectedQuality;
    private readonly HashSet<int> _selectedCids = [];
    private bool _isResolving;

    private CancellationTokenSource? _qrPollCts;

    public MainWindow()
    {
        InitializeComponent();

        SourceInitialized += OnWindowSourceInitialized;

        TasksItemsControl.ItemsSource = DownloadManager.Shared.Tasks;
        DownloadManager.Shared.Tasks.CollectionChanged += OnTasksCollectionChanged;
        DownloadManager.Shared.PropertyChanged += OnDownloadManagerPropertyChanged;

        _sessdata = DownloadManager.LoadConfig("BiliSessdata") ?? "";
        ManualCookieBox.Text = _sessdata;

        UpdateFolderSummary();
        UpdateQueueTelemetryUI();
        UpdateAuthSummaryUI();

        Loaded += async (_, _) =>
        {
            await RefreshAccountStatusAsync();
            TryInspectClipboardOnStartup();
        };
    }

    #region Windows 11 Liquid Glass / DWM Backdrop

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        if (WineCompat.IsRunningUnderWine) return;
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            // DWMWA_USE_IMMERSIVE_DARK_MODE = 20
            int darkMode = 1;
            _ = DwmSetWindowAttribute(hwnd, 20, ref darkMode, sizeof(int));

            // DWMWA_SYSTEMBACKDROP_TYPE = 38 (3 = DWMSBT_TRANSIENTWINDOW / Acrylic, 2 = Mica)
            int backdropType = 3;
            _ = DwmSetWindowAttribute(hwnd, 38, ref backdropType, sizeof(int));
        }
        catch
        {
            // Fallback gracefully on Windows 10 / Wine
        }
    }

    #endregion

    #region Header & Global Controls

    private void OnTasksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(UpdateQueueTelemetryUI);
    }

    private void OnDownloadManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            UpdateQueueTelemetryUI();
            if (e.PropertyName is nameof(DownloadManager.DownloadDirectory) or nameof(DownloadManager.DownloadDirectoryName))
            {
                UpdateFolderSummary();
            }
        });
    }

    private void UpdateFolderSummary()
    {
        string folderName = DownloadManager.Shared.DownloadDirectoryName;
        if (string.IsNullOrEmpty(folderName)) folderName = DownloadManager.Shared.DownloadDirectory;
        BottomFolderText.Text = $"保存至：{folderName}";
        FolderBtn.ToolTip = $"保存目录：{DownloadManager.Shared.DownloadDirectory}";
    }

    private void UpdateQueueTelemetryUI()
    {
        var dm = DownloadManager.Shared;
        int active = dm.ActiveCount;
        int paused = dm.PausedCount;
        double speed = dm.TotalSpeedBps;

        ActiveStatusDot.Fill = active > 0
            ? new SolidColorBrush(Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF));

        string speedStr = $"↓ {DownloadTaskItem.FormatSpeed(speed)}";
        if (active > 0) speedStr += $" · {active} 项进行中";
        else if (paused > 0) speedStr += $" · {paused} 项已暂停";
        HeaderTelemetryText.Text = speedStr;

        if (active > 0 || paused > 0)
        {
            MasterPauseBtn.Visibility = Visibility.Visible;
            MasterPauseBtn.Content = active > 0 ? "全部暂停" : "全部继续";
        }
        else
        {
            MasterPauseBtn.Visibility = Visibility.Collapsed;
        }

        EmptyQueuePlaceholder.Visibility = dm.Tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearCompletedBtn.Visibility = dm.Tasks.Any(t => t.IsCompleted) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MasterPauseBtn_Click(object sender, RoutedEventArgs e)
    {
        var dm = DownloadManager.Shared;
        if (dm.ActiveCount > 0) dm.PauseAll();
        else dm.ResumeAll();
        UpdateQueueTelemetryUI();
    }

    private void FolderBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new OpenFolderDialog
            {
                Title = "选择下载保存目录",
                InitialDirectory = DownloadManager.Shared.DownloadDirectory
            };
            if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            {
                DownloadManager.Shared.DownloadDirectory = dlg.FolderName;
                UpdateFolderSummary();
            }
        }
        catch (Exception ex)
        {
            ShowError($"打开目录选择器失败：{ex.Message}");
        }
    }

    #endregion

    #region URL Input & Stream Resolution

    private void TryInspectClipboardOnStartup()
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            string clip = BiliAPIService.SanitizeRawInput(Clipboard.GetText());
            if (string.IsNullOrEmpty(clip)) return;

            bool isBili = clip.Contains("bilibili.com/", StringComparison.OrdinalIgnoreCase) ||
                          clip.Contains("b23.tv/", StringComparison.OrdinalIgnoreCase) ||
                          clip.Contains("bili2233.cn/", StringComparison.OrdinalIgnoreCase) ||
                          BiliAPIService.ExtractBvid(clip) is not null;
            bool isYt = YouTubeAPIService.Shared.IsYouTubeInput(clip) &&
                        (clip.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                         clip.Contains("youtu.be", StringComparison.OrdinalIgnoreCase));

            if ((isBili || isYt) && string.IsNullOrWhiteSpace(UrlInputBox.Text))
            {
                UrlInputBox.Text = clip;
                _ = ResolveInputAsync();
            }
        }
        catch
        {
            // Clipboard may be locked by another process
        }
    }

    private void UrlInputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool hasText = !string.IsNullOrEmpty(UrlInputBox.Text);
        UrlPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearInputBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UrlInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = ResolveInputAsync();
        }
    }

    private void ClearInputBtn_Click(object sender, RoutedEventArgs e)
    {
        UrlInputBox.Text = "";
        ErrorBanner.Visibility = Visibility.Collapsed;
        ResolvedPanel.Visibility = Visibility.Collapsed;
        _resolvedVideo = null;
        _qualities.Clear();
        _selectedQuality = null;
        _selectedCids.Clear();
    }

    private void PasteBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                UrlInputBox.Text = Clipboard.GetText().Trim();
                _ = ResolveInputAsync();
            }
        }
        catch (Exception ex)
        {
            ShowError($"读取剪贴板失败：{ex.Message}");
        }
    }

    private void ResolveBtn_Click(object sender, RoutedEventArgs e)
    {
        _ = ResolveInputAsync();
    }

    private void DismissError_Click(object sender, RoutedEventArgs e)
    {
        ErrorBanner.Visibility = Visibility.Collapsed;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private async Task ResolveInputAsync()
    {
        string trimmed = UrlInputBox.Text.Trim();
        if (string.IsNullOrEmpty(trimmed) || _isResolving) return;

        _isResolving = true;
        ResolveBtn.IsEnabled = false;
        ResolveBtn.Content = "解析中...";
        ErrorBanner.Visibility = Visibility.Collapsed;

        try
        {
            if (YouTubeAPIService.Shared.IsYouTubeInput(trimmed))
            {
                var (info, opts) = await YouTubeAPIService.Shared.ResolveVideoAndQualitiesAsync(trimmed);
                _resolvedVideo = info;
                _selectedCids.Clear();
                if (info.Pages.Count > 0)
                {
                    _selectedCids.Add(info.Pages[0].Cid);
                }
                ApplyQualityOptions(opts);
                RenderResolvedVideoUI();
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
                RenderResolvedVideoUI();
            }
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            _isResolving = false;
            ResolveBtn.IsEnabled = true;
            ResolveBtn.Content = "解析";
        }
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
        _selectedQuality = opts.FirstOrDefault(o => !o.RequiresAuth) ?? opts.FirstOrDefault();
    }

    private void RenderResolvedVideoUI()
    {
        if (_resolvedVideo is null)
        {
            ResolvedPanel.Visibility = Visibility.Collapsed;
            return;
        }

        ResolvedPanel.Visibility = Visibility.Visible;
        PreviewTitleText.Text = _resolvedVideo.Title;
        PreviewPlatformBadge.Text = _resolvedVideo.Platform.BadgeText();
        PreviewMetaText.Text = $"{_resolvedVideo.OwnerName} · {FormatDuration(_resolvedVideo.Duration)}" +
                               (_resolvedVideo.Pages.Count > 1 ? $" · 共{_resolvedVideo.Pages.Count}集" : "");

        PreviewCoverImg.Source = null;
        if (!string.IsNullOrEmpty(_resolvedVideo.CoverUrl) && Uri.TryCreate(_resolvedVideo.CoverUrl, UriKind.Absolute, out var coverUri))
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = coverUri;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                PreviewCoverImg.Source = bmp;
            }
            catch
            {
                // Ignore cover load errors
            }
        }

        RenderQualityPills();
        RenderPagePills();
        UpdateTriggerDownloadButtonLabel();
    }

    private void RenderQualityPills()
    {
        QualityWrapPanel.Children.Clear();
        Style prominentStyle = (Style)FindResource("GlassProminentButton");
        Style normalStyle = (Style)FindResource("GlassPillButton");

        foreach (var opt in _qualities)
        {
            bool isSelected = _selectedQuality?.Id == opt.Id && !opt.RequiresAuth;
            var btn = new Button
            {
                Style = isSelected ? prominentStyle : normalStyle,
                Content = opt.RequiresAuth ? $"🔒 {opt.Label}" : opt.Label,
                ToolTip = opt.DetailTooltip,
                Margin = new Thickness(0, 0, 6, 4),
                Padding = new Thickness(9, 3, 9, 3),
                FontSize = 11,
                Opacity = opt.RequiresAuth ? 0.58 : 1.0,
                Tag = opt
            };
            btn.Click += QualityPill_Click;
            QualityWrapPanel.Children.Add(btn);
        }
    }

    private void QualityPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BiliQualityOption opt }) return;
        if (opt.RequiresAuth)
        {
            OpenAuthModal();
            return;
        }
        _selectedQuality = opt;
        RenderQualityPills();
    }

    private void RenderPagePills()
    {
        PagesWrapPanel.Children.Clear();
        if (_resolvedVideo is null || _resolvedVideo.Pages.Count <= 1)
        {
            PagesRowBorder.Visibility = Visibility.Collapsed;
            return;
        }

        PagesRowBorder.Visibility = Visibility.Visible;
        ToggleAllPagesBtn.Content = _selectedCids.Count == _resolvedVideo.Pages.Count ? "单选" : "全选";

        Style prominentStyle = (Style)FindResource("GlassProminentButton");
        Style normalStyle = (Style)FindResource("GlassPillButton");

        foreach (var page in _resolvedVideo.Pages)
        {
            bool isSelected = _selectedCids.Contains(page.Cid);
            var btn = new Button
            {
                Style = isSelected ? prominentStyle : normalStyle,
                Content = page.DisplayLabel,
                ToolTip = page.Part,
                Margin = new Thickness(0, 0, 6, 4),
                Padding = new Thickness(8, 2.5, 8, 2.5),
                FontSize = 11,
                Tag = page
            };
            btn.Click += PagePill_Click;
            PagesWrapPanel.Children.Add(btn);
        }
    }

    private async void PagePill_Click(object sender, RoutedEventArgs e)
    {
        if (_resolvedVideo is null || sender is not Button { Tag: BiliPage page }) return;

        if (_selectedCids.Contains(page.Cid))
        {
            if (_selectedCids.Count > 1)
                _selectedCids.Remove(page.Cid);
        }
        else
        {
            _selectedCids.Add(page.Cid);
        }

        RenderPagePills();
        UpdateTriggerDownloadButtonLabel();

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
                RenderQualityPills();
            }
            catch
            {
                // Keep existing quality options if refresh fails
            }
        }
    }

    private void ToggleAllPagesBtn_Click(object sender, RoutedEventArgs e)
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

        RenderPagePills();
        UpdateTriggerDownloadButtonLabel();
    }

    private void UpdateTriggerDownloadButtonLabel()
    {
        TriggerDownloadBtn.Content = _selectedCids.Count > 1
            ? $"↓ 下载 ({_selectedCids.Count})"
            : "↓ 下载";
    }

    private async void TriggerDownloadBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_resolvedVideo is null || _selectedQuality is null || _selectedQuality.RequiresAuth) return;

        var info = _resolvedVideo;
        var chosenQuality = _selectedQuality;
        var pagesToDownload = info.Pages.Where(p => _selectedCids.Contains(p.Cid)).ToList();
        if (pagesToDownload.Count == 0 && info.Pages.Count > 0)
        {
            pagesToDownload.Add(info.Pages[0]);
        }

        TriggerDownloadBtn.IsEnabled = false;
        try
        {
            foreach (var page in pagesToDownload)
            {
                if (info.Platform == VideoPlatform.YouTube ||
                    (pagesToDownload.Count == 1 && page.Cid == info.Pages[Math.Clamp(info.DefaultPageIndex, 0, info.Pages.Count - 1)].Cid))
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
        }
        finally
        {
            TriggerDownloadBtn.IsEnabled = true;
            UpdateQueueTelemetryUI();
        }
    }

    private static string FormatDuration(int seconds)
    {
        int m = seconds / 60;
        int s = seconds % 60;
        if (m >= 60)
        {
            int h = m / 60;
            int rm = m % 60;
            return $"{h}:{rm:D2}:{s:D2}";
        }
        return $"{m:D2}:{s:D2}";
    }

    #endregion

    #region Task Queue Item Actions

    private void TaskPauseResume_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTaskItem item })
        {
            DownloadManager.Shared.TogglePauseResume(item);
            UpdateQueueTelemetryUI();
        }
    }

    private void TaskPlay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTaskItem item } &&
            !string.IsNullOrEmpty(item.OutputFilePath) &&
            File.Exists(item.OutputFilePath))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = item.OutputFilePath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                ShowError($"无法打开文件：{ex.Message}");
            }
        }
    }

    private void TaskReveal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTaskItem item } &&
            !string.IsNullOrEmpty(item.OutputFilePath))
        {
            try
            {
                if (File.Exists(item.OutputFilePath))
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
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = item.DestinationDirectory,
                        UseShellExecute = true
                    });
                }
            }
            catch (Exception ex)
            {
                ShowError($"无法打开目录：{ex.Message}");
            }
        }
    }

    private void TaskRetry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTaskItem item })
        {
            DownloadManager.Shared.Retry(item);
            UpdateQueueTelemetryUI();
        }
    }

    private void TaskRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTaskItem item })
        {
            DownloadManager.Shared.Remove(item);
            UpdateQueueTelemetryUI();
        }
    }

    private void ClearCompletedBtn_Click(object sender, RoutedEventArgs e)
    {
        DownloadManager.Shared.ClearCompleted();
        UpdateQueueTelemetryUI();
    }

    #endregion

    #region Authentication (QR Code & SESSDATA Cookie)

    private async Task RefreshAccountStatusAsync()
    {
        if (string.IsNullOrWhiteSpace(_sessdata))
        {
            _accountInfo = null;
            UpdateAuthSummaryUI();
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
        // On NetworkError: preserve _sessdata so a transient network hiccup doesn't log the user out
        UpdateAuthSummaryUI();
    }

    private void UpdateAuthSummaryUI()
    {
        bool hasAuth = !string.IsNullOrWhiteSpace(_sessdata);
        LoginPromptBanner.Visibility = hasAuth ? Visibility.Collapsed : Visibility.Visible;

        if (_accountInfo is not null)
        {
            AuthHeaderBtn.Content = _accountInfo.IsVip ? $"{_accountInfo.Uname} · 大会员" : _accountInfo.Uname;
            BottomAuthDot.Fill = new SolidColorBrush(Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF));
            BottomAuthText.Text = _accountInfo.IsVip ? $"已登录：{_accountInfo.Uname}（大会员）" : $"已登录：{_accountInfo.Uname}";
        }
        else if (hasAuth)
        {
            AuthHeaderBtn.Content = "已配置凭据";
            BottomAuthDot.Fill = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
            BottomAuthText.Text = "已配置登录凭据";
        }
        else
        {
            AuthHeaderBtn.Content = "账号";
            BottomAuthDot.Fill = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
            BottomAuthText.Text = "未登录（点击扫码）";
        }
    }

    private void AuthHeaderBtn_Click(object sender, RoutedEventArgs e)
    {
        OpenAuthModal();
    }

    private void LoginPromptBanner_Click(object sender, MouseButtonEventArgs e)
    {
        OpenAuthModal();
    }

    private void OpenAuthModal()
    {
        AuthModalOverlay.Visibility = Visibility.Visible;
        ManualCookieBox.Text = _sessdata;

        if (_accountInfo is not null)
        {
            AuthLoggedInPanel.Visibility = Visibility.Visible;
            AuthQrPanel.Visibility = Visibility.Collapsed;
            AuthCookiePanel.Visibility = Visibility.Collapsed;
            AuthUserNameText.Text = _accountInfo.Uname;
            AuthVipBadge.Visibility = _accountInfo.IsVip ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            AuthLoggedInPanel.Visibility = Visibility.Collapsed;
            AuthCookiePanel.Visibility = Visibility.Collapsed;
            AuthQrPanel.Visibility = Visibility.Visible;
            _ = StartQrLoginFlowAsync();
        }
    }

    private void CloseAuthModal()
    {
        _qrPollCts?.Cancel();
        _qrPollCts = null;
        AuthModalOverlay.Visibility = Visibility.Collapsed;
    }

    private void AuthModalOverlay_MouseDown(object sender, MouseButtonEventArgs e)
    {
        CloseAuthModal();
    }

    private void AuthCard_StopPropagation(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void CloseAuthModal_Click(object sender, RoutedEventArgs e)
    {
        CloseAuthModal();
    }

    private void RefreshQr_Click(object sender, RoutedEventArgs e)
    {
        _ = StartQrLoginFlowAsync();
    }

    private void SwitchToCookie_Click(object sender, RoutedEventArgs e)
    {
        _qrPollCts?.Cancel();
        AuthQrPanel.Visibility = Visibility.Collapsed;
        AuthCookiePanel.Visibility = Visibility.Visible;
        ManualCookieBox.Text = _sessdata;
    }

    private void SwitchToQr_Click(object sender, RoutedEventArgs e)
    {
        AuthCookiePanel.Visibility = Visibility.Collapsed;
        AuthQrPanel.Visibility = Visibility.Visible;
        _ = StartQrLoginFlowAsync();
    }

    private async void ConfirmCookie_Click(object sender, RoutedEventArgs e)
    {
        _sessdata = ManualCookieBox.Text.Trim();
        DownloadManager.SaveConfig("BiliSessdata", _sessdata);
        WbiSigner.Shared.InvalidateCache();

        await RefreshAccountStatusAsync();
        CloseAuthModal();
        await RefreshCurrentBiliQualitiesAfterAuthChangeAsync();
    }

    private async void LogoutBtn_Click(object sender, RoutedEventArgs e)
    {
        _sessdata = "";
        _accountInfo = null;
        DownloadManager.SaveConfig("BiliSessdata", "");
        WbiSigner.Shared.InvalidateCache();
        UpdateAuthSummaryUI();

        AuthLoggedInPanel.Visibility = Visibility.Collapsed;
        AuthQrPanel.Visibility = Visibility.Visible;
        _ = StartQrLoginFlowAsync();

        await RefreshCurrentBiliQualitiesAfterAuthChangeAsync();
    }

    private async Task StartQrLoginFlowAsync()
    {
        _qrPollCts?.Cancel();
        var cts = new CancellationTokenSource();
        _qrPollCts = cts;
        var ct = cts.Token;

        QrCodeImg.Source = null;
        QrStatusText.Text = "正在生成登录二维码...";

        QrLoginSession session;
        try
        {
            session = await BiliAPIService.Shared.GenerateQrCodeAsync();
            if (ct.IsCancellationRequested) return;
            QrCodeImg.Source = QrCodeGenerator.CreateQrBitmap(session.Url, 240);
            QrStatusText.Text = "请使用哔哩哔哩客户端扫码登录";
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                QrStatusText.Text = $"二维码加载失败：{ex.Message}";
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
                        QrStatusText.Text = "已扫码，请在手机端确认登录";
                        break;
                    case QrPollState.Expired:
                        QrStatusText.Text = "二维码已过期，请点击刷新";
                        return;
                    case QrPollState.Success:
                        if (!string.IsNullOrEmpty(res.Cookie))
                        {
                            _sessdata = res.Cookie;
                            DownloadManager.SaveConfig("BiliSessdata", _sessdata);
                            QrStatusText.Text = "登录成功，正在同步高画质权限...";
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
                // Ignore transient network poll error
            }
        }
    }

    private async Task RefreshCurrentBiliQualitiesAfterAuthChangeAsync()
    {
        if (_resolvedVideo is null || _resolvedVideo.Platform != VideoPlatform.Bilibili)
            return;

        int cid = _selectedCids.FirstOrDefault();
        var activePage = _resolvedVideo.Pages.FirstOrDefault(p => p.Cid == cid) ?? _resolvedVideo.Pages.FirstOrDefault();
        if (activePage is null) return;

        try
        {
            var opts = await BiliAPIService.Shared.FetchQualityOptionsAsync(
                activePage.Bvid ?? _resolvedVideo.Bvid,
                activePage.Cid,
                _sessdata,
                activePage.EpId);
            _selectedQuality = opts.FirstOrDefault(o => !o.RequiresAuth) ?? opts.FirstOrDefault();
            _qualities = opts;
            RenderQualityPills();
        }
        catch
        {
            // Ignore
        }
    }

    #endregion

    #region Bottom-Right Easter Egg

    private void EasterEggDotBtn_Click(object sender, RoutedEventArgs e)
    {
        // From 2024-01-30: 2026-11-07 is 1012 days, incrementing by 1 each day thereafter.
        DateTime startDate = new(2024, 1, 30);
        int days = Math.Max(0, (DateTime.Today - startDate).Days);
        EasterEggDaysText.Text = $"Eric与Eva认识{days}天，我们是永远的最好的朋友！";
        EasterEggPopup.IsOpen = !EasterEggPopup.IsOpen;
    }

    #endregion
}
