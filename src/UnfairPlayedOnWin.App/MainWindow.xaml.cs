using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using UnfairPlayedOnWin.Core;

namespace UnfairPlayedOnWin.App;

public partial class MainWindow : Window
{
    private static readonly Regex BundleIdPattern =
        new(@"^[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+$", RegexOptions.CultureInvariant);

    private readonly IpaInspector _ipaInspector = new();
    private readonly CarrierIpaBuilder _carrierBuilder = new();
    private readonly DeviceAgentClient _deviceAgent = new();
    private readonly ObservableCollection<IpaRow> _items = [];
    private string BuiltInCarrierTemplate =>
        Path.Combine(AppContext.BaseDirectory, "assets", "carrier-template-unsigned.ipa");

    public MainWindow()
    {
        InitializeComponent();
        IpaList.ItemsSource = _items;
        UpdateEmptyState();
    }

    private async void ImportIpa_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 IPA",
            Filter = "iOS App Archive (*.ipa)|*.ipa|所有文件 (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        SetBusy(true);
        try
        {
            foreach (var path in dialog.FileNames)
            {
                if (_items.Any(item => string.Equals(item.Path, Path.GetFullPath(path),
                        StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                FooterStatus.Text = $"正在检查 {Path.GetFileName(path)}…";
                var result = await _ipaInspector.InspectAsync(path);
                _items.Add(IpaRow.From(result));
            }

            FooterStatus.Text = $"已检查 {_items.Count} 个 IPA 文件。当前仅完成归档结构与 SHA-256 检查。";
            if (_items.Count > 0 && IpaList.SelectedIndex < 0)
            {
                IpaList.SelectedIndex = 0;
            }
        }
        catch (IpaInspectionException exception)
        {
            FooterStatus.Text = exception.Message;
            MessageBox.Show(this, exception.Message, "IPA 检查失败",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (IOException exception)
        {
            FooterStatus.Text = "读取文件失败。";
            MessageBox.Show(this, exception.Message, "文件读取失败",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            UpdateEmptyState();
        }
    }

    private async void RefreshDevices_Click(object sender, RoutedEventArgs e)
    {
        SetDeviceActionsEnabled(false);
        DeviceHeadline.Text = "正在检查 USB 设备…";
        try
        {
            var health = await _deviceAgent.GetHealthAsync();
            var devices = await _deviceAgent.ListDevicesAsync();
            DeviceList.ItemsSource = devices;
            DeviceList.Visibility = devices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            DeviceStatusText.Text = $"Device Agent {health.Pymobiledevice3Version}";

            if (!health.AppleMobileDeviceServicePresent)
            {
                DeviceHeadline.Text = "Apple Mobile Device Service 未检测到";
                DeviceDetail.Text = "请安装 Apple 桌面版 iTunes 后重新连接 iPhone。";
            }
            else if (devices.Count == 0)
            {
                DeviceHeadline.Text = "未发现 USB iPhone";
                DeviceDetail.Text = "确认手机已解锁、点选“信任此电脑”，并检查数据线连接。";
            }
            else
            {
                DeviceHeadline.Text = $"发现 {devices.Count} 台设备";
                DeviceDetail.Text = devices.Count == 1
                    ? $"USB 已连接 · iOS 设备 UDID：{devices[0].Udid}"
                    : "请选择本次任务使用的设备。";
                DeviceList.SelectedIndex = 0;
            }

            FooterStatus.Text = "设备列表已从 USB/usbmux 实时刷新。";
        }
        catch (DeviceAgentException exception)
        {
            DeviceHeadline.Text = "设备探测失败";
            DeviceDetail.Text = exception.Message;
            DeviceStatusText.Text = "Device Agent 不可用";
            FooterStatus.Text = exception.Message;
        }
        finally
        {
            SetDeviceActionsEnabled(true);
        }
    }

    private async void BuildCarrier_Click(object sender, RoutedEventArgs e)
    {
        var templatePath = BuiltInCarrierTemplate;
        var targetPath = (IpaList.SelectedItem as IpaRow)?.Path ?? string.Empty;
        if (!File.Exists(templatePath))
        {
            ShowOperationError($"内置 Carrier 模板缺失：{templatePath}");
            return;
        }

        if (!File.Exists(targetPath))
        {
            ShowOperationError("请先导入并选择一个目标 IPA。");
            return;
        }

        var suggestedName = $"{Path.GetFileNameWithoutExtension(targetPath)}-carrier-unsigned.ipa";
        var dialog = new SaveFileDialog
        {
            Title = "保存未签名 Carrier IPA",
            FileName = suggestedName,
            DefaultExt = ".ipa",
            AddExtension = true,
            Filter = "iOS App Archive (*.ipa)|*.ipa",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        SetDeviceActionsEnabled(false);
        AppendOperationLog("正在嵌入目标 App 并生成未签名 Carrier IPA…");
        try
        {
            var result = await _carrierBuilder.BuildAsync(templatePath, targetPath, dialog.FileName);
            var inspected = await _ipaInspector.InspectAsync(result.Path);
            if (_items.All(item => !string.Equals(item.Path, inspected.Path, StringComparison.OrdinalIgnoreCase)))
            {
                _items.Add(IpaRow.From(inspected));
            }

            UpdateEmptyState();
            CarrierIpaPath.Text = result.Path;
            TargetIpaPath.Text = targetPath;
            OutputFileName.Text = $"{result.EmbeddedAppName}-PARTIAL.ipa";
            AppendOperationLog(
                $"已生成：{result.Path}（{result.SizeBytes:N0} bytes，嵌入 {result.EmbeddedAppName}，复制 SINF {result.ReplicatedSinfPaths} 处）。");
            AppendOperationLog("下一步：用 AltStore/SideStore 手动签名安装；启动后以设备日志中的 [DECRYPTED] 为准。");
            FooterStatus.Text = $"未签名 Carrier 已生成：{result.Path}";
        }
        catch (Exception exception) when (exception is CarrierBuildException or IpaInspectionException or IOException)
        {
            AppendOperationLog("生成失败：" + exception.Message);
            ShowOperationError(exception.Message);
        }
        finally
        {
            SetDeviceActionsEnabled(true);
        }
    }

    private void IpaList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (IpaList.SelectedItem is not IpaRow row)
        {
            SelectedTargetText.Text = "未选择";
            BuildCarrierButton.IsEnabled = false;
            return;
        }

        SelectedTargetText.Text = $"{row.DisplayName}\n{row.Path}";
        TargetIpaPath.Text = row.Path;
        OutputFileName.Text = $"{Path.GetFileNameWithoutExtension(row.Path)}-decrypted.ipa";
        BuildCarrierButton.IsEnabled = true;
    }

    private async void InstallCarrier_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetDeviceOperationInputs(out var device, out var bundleId))
        {
            return;
        }

        var ipaPath = CarrierIpaPath.Text.Trim();
        if (!File.Exists(ipaPath) || !string.Equals(Path.GetExtension(ipaPath), ".ipa",
                StringComparison.OrdinalIgnoreCase))
        {
            ShowOperationError("请先选择有效的辅助 App .ipa 文件。");
            return;
        }

        SetDeviceActionsEnabled(false);
        AppendOperationLog($"安装到设备 {device.Udid}…");
        try
        {
            var result = await _deviceAgent.InstallAsync(device.Udid, ipaPath);
            AppendOperationLog($"安装命令完成：{result.Output}");
            FooterStatus.Text = $"辅助 App 安装命令完成：{bundleId}";
        }
        catch (DeviceAgentException exception)
        {
            AppendOperationLog("安装失败：" + exception.Message);
            ShowOperationError(exception.Message);
        }
        finally
        {
            SetDeviceActionsEnabled(true);
        }
    }

    private async void LaunchExport_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetDeviceOperationInputs(out var device, out var bundleId))
        {
            return;
        }

        SetDeviceActionsEnabled(false);
        AppendOperationLog($"启动 {bundleId} 并请求执行设备端导出…");
        try
        {
            var result = await _deviceAgent.LaunchAsync(
                device.Udid,
                bundleId,
                new Dictionary<string, string>
                {
                    ["FPD_AUTORUN"] = "export",
                    ["FPD_EXIT"] = "1"
                });
            AppendOperationLog("启动命令已返回：" + result.Output);
            FooterStatus.Text = "已向设备请求启动辅助 App；等待设备端处理完成。";
        }
        catch (DeviceAgentException exception)
        {
            AppendOperationLog("启动失败：" + exception.Message);
            ShowOperationError(exception.Message);
        }
        finally
        {
            SetDeviceActionsEnabled(true);
        }
    }

    private async void PushTarget_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetDeviceOperationInputs(out var device, out var bundleId))
        {
            return;
        }

        var ipaPath = TargetIpaPath.Text.Trim();
        if (!File.Exists(ipaPath) ||
            !string.Equals(Path.GetExtension(ipaPath), ".ipa", StringComparison.OrdinalIgnoreCase))
        {
            ShowOperationError("请先选择待处理的加密 IPA。");
            return;
        }

        var remoteName = Path.GetFileName(ipaPath);
        SetDeviceActionsEnabled(false);
        AppendOperationLog($"推送 {remoteName} 到辅助 App Documents…");
        try
        {
            await _deviceAgent.PushDocumentAsync(
                device.Udid,
                bundleId,
                $"Documents/{remoteName}",
                ipaPath);
            AppendOperationLog("目标 IPA 已写入设备 Documents。");

            var result = await _deviceAgent.LaunchAsync(
                device.Udid,
                bundleId,
                new Dictionary<string, string>
                {
                    ["FPD_AUTORUN"] = "ipa",
                    ["FPD_INPUT"] = remoteName,
                    ["FPD_EXIT"] = "1"
                });
            AppendOperationLog("已启动外部 IPA 处理：" + result.Output);
            FooterStatus.Text = "目标 IPA 已推送，设备端正在处理。";
        }
        catch (DeviceAgentException exception)
        {
            AppendOperationLog("推送或启动失败：" + exception.Message);
            ShowOperationError(exception.Message);
        }
        finally
        {
            SetDeviceActionsEnabled(true);
        }
    }

    private async void PullExport_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetDeviceOperationInputs(out var device, out var bundleId))
        {
            return;
        }

        var fileName = OutputFileName.Text.Trim();
        if (!string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(fileName), ".ipa", StringComparison.OrdinalIgnoreCase))
        {
            ShowOperationError("输出文件名必须是单个 .ipa 文件名，不能包含目录。");
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "保存设备导出的 IPA",
            FileName = fileName,
            DefaultExt = ".ipa",
            AddExtension = true,
            Filter = "iOS App Archive (*.ipa)|*.ipa",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        SetDeviceActionsEnabled(false);
        AppendOperationLog($"从 Documents/Decrypted/{fileName} 拉取文件…");
        try
        {
            var result = await _deviceAgent.PullDocumentAsync(
                device.Udid,
                bundleId,
                $"Decrypted/{fileName}",
                dialog.FileName);
            var inspected = await _ipaInspector.InspectAsync(dialog.FileName);
            if (_items.All(item => !string.Equals(item.Path, inspected.Path, StringComparison.OrdinalIgnoreCase)))
            {
                _items.Add(IpaRow.From(inspected));
            }
            UpdateEmptyState();

            AppendOperationLog($"已拉回并通过 IPA 归档结构检查（{result.SizeBytes ?? inspected.SizeBytes:N0} bytes）。");
            AppendOperationLog("注意：当前版本尚未实现 Mach-O cryptid 全架构校验；成功必须同时满足设备日志全部 [DECRYPTED] 且本地 cryptid=0。");
            FooterStatus.Text = $"设备结果已保存：{dialog.FileName}";
        }
        catch (Exception exception) when (exception is DeviceAgentException or IpaInspectionException or IOException)
        {
            AppendOperationLog("拉取或检查失败：" + exception.Message);
            ShowOperationError(exception.Message);
        }
        finally
        {
            SetDeviceActionsEnabled(true);
        }
    }

    private bool TryGetDeviceOperationInputs(out DeviceInfo device, out string bundleId)
    {
        device = DeviceList.SelectedItem as DeviceInfo
                 ?? new DeviceInfo(string.Empty, string.Empty, false);
        bundleId = CarrierBundleId.Text.Trim();

        if (string.IsNullOrEmpty(device.Udid))
        {
            ShowOperationError("请先刷新并选择一台 USB 连接的 iPhone。");
            return false;
        }

        if (!BundleIdPattern.IsMatch(bundleId))
        {
            ShowOperationError("请输入有效的辅助 App Bundle ID。");
            return false;
        }

        return true;
    }

    private void SetDeviceActionsEnabled(bool enabled)
    {
        RefreshDevicesButton.IsEnabled = enabled;
        BuildCarrierButton.IsEnabled = enabled && IpaList.SelectedItem is not null;
        InstallCarrierButton.IsEnabled = enabled;
        PushTargetButton.IsEnabled = enabled;
        LaunchExportButton.IsEnabled = enabled;
        PullExportButton.IsEnabled = enabled;
    }

    private void AppendOperationLog(string message)
    {
        OperationLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        OperationLog.ScrollToEnd();
    }

    private void ShowOperationError(string message)
    {
        FooterStatus.Text = message;
        MessageBox.Show(this, message, "设备操作失败",
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void SetBusy(bool isBusy)
    {
        ImportIpaButton.IsEnabled = !isBusy;
        RefreshDevicesButton.IsEnabled = !isBusy;
        BuildCarrierButton.IsEnabled = !isBusy && IpaList.SelectedItem is not null;
        Mouse.OverrideCursor = isBusy ? Cursors.Wait : null;
    }

    private void UpdateEmptyState()
    {
        EmptyState.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Window_Closed(object? sender, EventArgs e)
    {
        await _deviceAgent.DisposeAsync();
    }

    private sealed record IpaRow(string Path, string MainApp, long SizeBytes, string Sha256)
    {
        public string DisplayName => System.IO.Path.GetFileNameWithoutExtension(Path);
        public string SizeLabel => SizeBytes >= 1024L * 1024 * 1024
            ? $"{SizeBytes / (1024d * 1024 * 1024):0.0} GB"
            : $"{SizeBytes / (1024d * 1024):0.0} MB";
        public string StateLabel => $"结构有效 · {MainApp}";

        public static IpaRow From(IpaInspectionResult result) =>
            new(result.Path, result.MainAppBundlePath, result.SizeBytes, result.Sha256);
    }
}
