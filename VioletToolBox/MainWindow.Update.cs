using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace WpfApp1
{
    public partial class MainWindow
    {
        private OnlineUpdateManifest? _availableUpdate;
        private bool _isCheckingUpdate;
        private bool _isDownloadingUpdate;
        private bool _isApplyingUpdate;
        private bool _onlineUpdateUiInitialized;
        private CancellationTokenSource? _updateCheckCts;

        private void InitializeOnlineUpdateUi()
        {
            if (_onlineUpdateUiInitialized)
            {
                return;
            }

            _onlineUpdateUiInitialized = true;

            if (UpdateVersionText != null)
            {
                UpdateVersionText.Text = "当前版本：v" + OnlineUpdateService.CurrentVersionDisplay;
            }

            if (UpdateStatusText != null)
            {
                UpdateStatusText.Text = "尚未检查更新";
            }

            if (UpdateProgressBar != null)
            {
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                UpdateProgressBar.Value = 0;
            }

            if (UpdateNotesScroll != null)
            {
                UpdateNotesScroll.Visibility = Visibility.Collapsed;
            }

            if (InstallUpdateButton != null)
            {
                InstallUpdateButton.IsEnabled = false;
            }

            this.Loaded += OnlineUpdate_Loaded;
        }

        private async void OnlineUpdate_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                await Task.Delay(4000);
            }
            catch
            {
                return;
            }

            if (!_isCheckingUpdate && !_isDownloadingUpdate && !_isApplyingUpdate && _availableUpdate == null)
            {
                await CheckForUpdatesAsync(silent: true);
            }
        }

        private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
        {
            await CheckForUpdatesAsync(silent: false);
        }

        private async Task CheckForUpdatesAsync(bool silent)
        {
            if (_isCheckingUpdate || _isDownloadingUpdate || _isApplyingUpdate)
            {
                return;
            }

            _isCheckingUpdate = true;
            _updateCheckCts?.Cancel();
            _updateCheckCts?.Dispose();
            _updateCheckCts = new CancellationTokenSource();

            if (CheckUpdateButton != null)
            {
                CheckUpdateButton.IsEnabled = false;
            }

            if (UpdateStatusText != null)
            {
                UpdateStatusText.Text = silent ? "后台检查更新中..." : "正在检查更新...";
            }

            if (UpdateProgressBar != null)
            {
                UpdateProgressBar.Value = 0;
                UpdateProgressBar.Visibility = Visibility.Collapsed;
            }

            try
            {
                OnlineUpdateCheckResult result = await OnlineUpdateService.CheckForUpdatesAsync(_updateCheckCts.Token);

                if (!result.Succeeded)
                {
                    string error = string.IsNullOrWhiteSpace(result.ErrorMessage) ? "网络不可用" : result.ErrorMessage!;
                    SetOnlineUpdateStatus("检查更新失败：" + error + "（不影响现有功能）");

                    if (!silent)
                    {
                        System.Windows.MessageBox.Show(
                            "检查更新失败：" + error + "\n\n可稍后重试，或在 Data\\update-mirrors.txt 中填写可用的 GitHub 镜像前缀。",
                            "检查更新",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    }
                    return;
                }

                if (result.HasUpdate && result.Manifest != null && result.LatestVersion != null)
                {
                    _availableUpdate = result.Manifest;
                    string versionText = OnlineUpdateService.FormatVersion(result.LatestVersion);
                    string notes = string.IsNullOrWhiteSpace(result.Manifest.Notes)
                        ? "暂无更新说明"
                        : result.Manifest.Notes.Trim();

                    if (UpdateNotesText != null)
                    {
                        UpdateNotesText.Text = "更新内容：\n" + notes;
                    }

                    if (UpdateNotesScroll != null)
                    {
                        UpdateNotesScroll.Visibility = Visibility.Visible;
                    }

                    if (InstallUpdateButton != null)
                    {
                        InstallUpdateButton.IsEnabled = true;
                    }

                    SetOnlineUpdateStatus($"发现新版本 v{versionText}，可点击“下载并安装”");

                    if (!silent)
                    {
                        System.Windows.MessageBox.Show(
                            $"发现新版本 v{versionText}。\n\n{notes}\n\n点击“下载并安装”即可更新。",
                            "发现新版本",
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                    }
                }
                else
                {
                    _availableUpdate = null;
                    if (InstallUpdateButton != null)
                    {
                        InstallUpdateButton.IsEnabled = false;
                    }

                    if (UpdateNotesScroll != null)
                    {
                        UpdateNotesScroll.Visibility = Visibility.Collapsed;
                    }

                    SetOnlineUpdateStatus("当前已是最新版本 v" + OnlineUpdateService.CurrentVersionDisplay);

                    if (!silent)
                    {
                        System.Windows.MessageBox.Show(
                            $"当前已是最新版本 v{OnlineUpdateService.CurrentVersionDisplay}。",
                            "检查更新",
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                SetOnlineUpdateStatus("检查更新已取消");
            }
            catch (Exception ex)
            {
                SetOnlineUpdateStatus("检查更新失败：" + ex.Message);
                if (!silent)
                {
                    System.Windows.MessageBox.Show(
                        "检查更新失败：" + ex.Message,
                        "检查更新",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
            finally
            {
                _isCheckingUpdate = false;
                if (CheckUpdateButton != null)
                {
                    CheckUpdateButton.IsEnabled = !_isDownloadingUpdate && !_isApplyingUpdate;
                }
            }
        }

        private async void InstallUpdateButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isCheckingUpdate || _isDownloadingUpdate || _isApplyingUpdate)
            {
                return;
            }

            OnlineUpdateManifest? manifest = _availableUpdate;
            if (manifest == null)
            {
                await CheckForUpdatesAsync(silent: false);
                return;
            }

            _isDownloadingUpdate = true;
            if (CheckUpdateButton != null)
            {
                CheckUpdateButton.IsEnabled = false;
            }
            if (InstallUpdateButton != null)
            {
                InstallUpdateButton.IsEnabled = false;
            }
            if (UpdateProgressBar != null)
            {
                UpdateProgressBar.Value = 0;
                UpdateProgressBar.Visibility = Visibility.Visible;
            }

            SetOnlineUpdateStatus("正在准备下载更新...");

            var progress = new Progress<OnlineUpdateDownloadProgress>(info =>
            {
                if (UpdateProgressBar != null)
                {
                    UpdateProgressBar.Value = Math.Clamp(info.Percent, 0, 100);
                }

                string sourceText = info.SourceCount > 0
                    ? $"（线路 {info.SourceIndex}/{info.SourceCount}）"
                    : "";
                SetOnlineUpdateStatus($"正在下载更新 {info.Percent:0}% {sourceText}");
            });

            try
            {
                OnlineUpdateDownloadResult download = await OnlineUpdateService.DownloadUpdateAsync(manifest, progress);
                SetOnlineUpdateStatus("下载完成，校验通过，正在准备更新包...");

                PreparedOnlineUpdate prepared = OnlineUpdateService.PrepareUpdateInstall(manifest, download.FilePath);
                if (UpdateProgressBar != null)
                {
                    UpdateProgressBar.Value = 100;
                }

                SetOnlineUpdateStatus("更新包已准备好，等待确认重启安装");

                MessageBoxResult answer = System.Windows.MessageBox.Show(
                    "新版本已下载、SHA256 校验通过。\n\n现在关闭程序并安装更新吗？\n更新会替换程序文件，Data 目录下的数据、日志和备份都会保留。",
                    "安装更新",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (answer != MessageBoxResult.Yes)
                {
                    SetOnlineUpdateStatus("更新包已下载，可稍后再次点击“下载并安装”");
                    return;
                }

                await ExitAndApplyUpdateAsync(prepared);
            }
            catch (Exception ex)
            {
                SetOnlineUpdateStatus("更新失败：" + ex.Message);
                System.Windows.MessageBox.Show(
                    "更新失败：" + ex.Message + "\n\n原版本文件未被改动，可稍后重试。",
                    "更新失败",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                _isDownloadingUpdate = false;
                if (!_isApplyingUpdate)
                {
                    if (CheckUpdateButton != null)
                    {
                        CheckUpdateButton.IsEnabled = true;
                    }
                    if (InstallUpdateButton != null)
                    {
                        InstallUpdateButton.IsEnabled = _availableUpdate != null;
                    }
                    if (UpdateProgressBar != null && UpdateProgressBar.Value < 100)
                    {
                        UpdateProgressBar.Visibility = Visibility.Collapsed;
                    }
                }
            }
        }

        private async Task ExitAndApplyUpdateAsync(PreparedOnlineUpdate prepared)
        {
            _isApplyingUpdate = true;

            try
            {
                deviceStatusTimer?.Stop();
                deviceStatusTimer = null;
            }
            catch
            {
            }

            try
            {
                StopAutoMirrorTimer();
            }
            catch
            {
            }

            try
            {
                this.Hide();
            }
            catch
            {
            }

            try
            {
                await KillAllAdbAndFastbootProcesses();
            }
            catch
            {
            }

            string[] scrcpyCommands =
            {
                "/f /im scrcpy.exe",
                "/f /im scrcpy-server.exe",
                "/f /im scrcpy*"
            };

            foreach (string args in scrcpyCommands)
            {
                try
                {
                    var taskKillInfo = new ProcessStartInfo
                    {
                        FileName = "taskkill",
                        Arguments = args,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };

                    using Process? taskKillProcess = Process.Start(taskKillInfo);
                    taskKillProcess?.WaitForExit(3000);
                }
                catch
                {
                }
            }

            await Task.Delay(300);

            try
            {
                string downloadPath = Path.Combine(PortablePaths.DownloadRoot, "Smart Tool Download");
                if (Directory.Exists(downloadPath))
                {
                    Directory.Delete(downloadPath, true);
                }
            }
            catch
            {
            }

            OnlineUpdateService.StartUpdateInstaller(prepared);
            await Task.Delay(300);

            System.Windows.Application.Current.Shutdown();
        }

        private void SetOnlineUpdateStatus(string text)
        {
            if (UpdateStatusText != null)
            {
                UpdateStatusText.Text = text;
            }
        }
    }
}