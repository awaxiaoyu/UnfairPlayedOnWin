using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using Unfairplayed.Windows.Core;

namespace Unfairplayed.Windows.App;

public partial class MainWindow : Window
{
    private readonly IpaInspector _ipaInspector = new();
    private readonly DeviceAgentClient _deviceAgent = new();
    private readonly ObservableCollection<IpaRow> _items = [];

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
        RefreshDevicesButton.IsEnabled = false;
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
            RefreshDevicesButton.IsEnabled = true;
        }
    }

    private void SetBusy(bool isBusy)
    {
        ImportIpaButton.IsEnabled = !isBusy;
        RefreshDevicesButton.IsEnabled = !isBusy;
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
