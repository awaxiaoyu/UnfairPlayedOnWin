using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using UnfairPlayedOnWin.Core;

namespace UnfairPlayedOnWin.App;

public partial class MainWindow : Window
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly Regex BundleIdPattern = new(@"^[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+$");
    private static readonly string StateDirectory = Environment.GetEnvironmentVariable("UNFAIRPLAYED_STATE_DIRECTORY") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnfairPlayedOnWin");
    private readonly TaskStore _store = new(Environment.GetEnvironmentVariable("UNFAIRPLAYED_TASK_ROOT") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "UnfairPlayedOnWin", "Tasks"));
    private readonly ObservableCollection<IpaRow> _ipas = [];
    private readonly ObservableCollection<string> _dylibs = [];
    private readonly ObservableCollection<WorkTask> _tasks = [];
    private readonly ToolRunner _runner = new();
    private CancellationTokenSource? _cancellation;
    private WorkTask? _activeTask;
    private bool _closeRequested;
    private bool _consoleCollapsed;
    private int _previousTabIndex;
    private string TemplatePath => Path.Combine(AppContext.BaseDirectory, "assets", "carrier-template-unsigned.ipa");
    private string AgentScript(string name) => Path.Combine(AppContext.BaseDirectory, "device-agent", name);

    public MainWindow()
    {
        ThemeManager.EnsureResourcesLoaded();
        InitializeComponent();
        IpaList.ItemsSource = _ipas;
        DylibList.ItemsSource = _dylibs;
        HistoryList.ItemsSource = _tasks;
        _ipas.CollectionChanged += Ipas_CollectionChanged;
        DebugTool.SelectedIndex = 0;
        PythonPath.Text = Environment.GetEnvironmentVariable("UNFAIRPLAYED_DEVICE_AGENT_PYTHON") ?? @"D:\pymobiledevice3\agent\Scripts\python.exe";
        Directory.CreateDirectory(StateDirectory);

        SourceInitialized += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this);
            StartAmbientOrbMotion();
        };
        StateChanged += (_, _) => UpdateMaximizeGlyph();
        ThemeManager.ThemeChanged += _ => UpdateThemeButtonState();

        _store.Logged += (task, text) => Dispatcher.BeginInvoke(() =>
        {
            if (_activeTask == task || HistoryList.SelectedItem == task)
                AppendLog(text);
            HistoryList.Items.Refresh();
            if (_activeTask == task)
            {
                FooterStatus.Text = $"{task.Title} · {task.Stage} · {task.State}";
                TitleBusyText.Text = $"{task.Title} · {task.Stage}";
            }
        });

        try
        {
            foreach (var task in _store.Load())
                _tasks.Add(task);
            LoadSettings();
            if (_ipas.Count > 0)
                IpaList.SelectedIndex = 0;
            UpdateIpaVaultChrome();
            UpdateThemeButtonState();
            AppendLog($"任务目录：{_store.Root}\n已恢复 {_tasks.Count} 条任务记录。中断任务需手动点击恢复。");
        }
        catch (Exception exception) { ReportError(exception); }
    }

    #region Fluent Shell, Theme & Motion

    private void StartAmbientOrbMotion()
    {
        if (Orb1Transform is null || Orb2Transform is null)
            return;

        var orb1X = new DoubleAnimation(0, 60, TimeSpan.FromSeconds(14))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        var orb1Y = new DoubleAnimation(0, 42, TimeSpan.FromSeconds(18))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        var orb2X = new DoubleAnimation(0, -54, TimeSpan.FromSeconds(16))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        var orb2Y = new DoubleAnimation(0, -38, TimeSpan.FromSeconds(20))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };

        Orb1Transform.BeginAnimation(TranslateTransform.XProperty, orb1X);
        Orb1Transform.BeginAnimation(TranslateTransform.YProperty, orb1Y);
        Orb2Transform.BeginAnimation(TranslateTransform.XProperty, orb2X);
        Orb2Transform.BeginAnimation(TranslateTransform.YProperty, orb2Y);
    }

    private void ThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        var next = ThemeManager.CycleMode(ThemeManager.CurrentMode);
        Point? origin = null;
        if (ThemeToggleButton is not null && RootHost is not null && ThemeToggleButton.IsLoaded)
        {
            var pt = ThemeToggleButton.TranslatePoint(
                new Point(ThemeToggleButton.ActualWidth / 2, ThemeToggleButton.ActualHeight / 2),
                RootHost);
            origin = pt;
        }
        ThemeManager.SwitchTheme(next, this, ThemeTransitionHost, origin);
        SaveSettings();
    }

    private void UpdateThemeButtonState()
    {
        if (ThemeIcon is null || ThemeLabel is null)
            return;

        switch (ThemeManager.CurrentMode)
        {
            case AppThemeMode.Dark:
                ThemeIcon.Text = "\uE708"; // QuietHours / Moon
                ThemeLabel.Text = "暗黑";
                break;
            case AppThemeMode.Light:
                ThemeIcon.Text = "\uE706"; // Brightness / Sun
                ThemeLabel.Text = "浅色";
                break;
            default:
                ThemeIcon.Text = ThemeManager.IsDark ? "\uE708" : "\uE706";
                ThemeLabel.Text = ThemeManager.IsDark ? "跟随(暗)" : "跟随(亮)";
                break;
        }
    }

    private void NavItem_Checked(object sender, RoutedEventArgs e)
    {
        if (WorkTabs is null || sender is not RadioButton radio)
            return;
        if (int.TryParse(radio.Tag?.ToString(), out var index) && index >= 0 && index < WorkTabs.Items.Count)
        {
            if (WorkTabs.SelectedIndex != index)
                WorkTabs.SelectedIndex = index;
            AnimateNavIndicator(radio);
        }
    }

    private void WorkTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != WorkTabs || WorkTabs is null)
            return;

        var newIndex = WorkTabs.SelectedIndex;
        var direction = newIndex >= _previousTabIndex ? 1 : -1;
        _previousTabIndex = newIndex;

        var navButtons = new[] { NavCarrier, NavInjection, NavDebug, NavHistory };
        if (newIndex >= 0 && newIndex < navButtons.Length)
        {
            var targetNav = navButtons[newIndex];
            if (targetNav is not null)
            {
                if (targetNav.IsChecked != true)
                    targetNav.IsChecked = true;
                AnimateNavIndicator(targetNav);
            }
        }

        if (WorkTabs.SelectedItem is TabItem { Content: FrameworkElement content } && IsLoaded)
            FluentMotion.AnimatePageSwitch(content, direction);
    }

    private void AnimateNavIndicator(RadioButton targetNav)
    {
        if (NavIndicator is null || NavRailStack is null || !targetNav.IsLoaded)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            if (!targetNav.IsLoaded)
                return;

            var point = targetNav.TranslatePoint(new Point(0, 0), NavRailStack);
            var indicatorHeight = Math.Max(20, targetNav.ActualHeight - 20);
            FluentMotion.AnimateIndicator(NavIndicator, point.Y, indicatorHeight);
        });
    }

    private void ToggleConsole_Click(object sender, RoutedEventArgs e)
    {
        _consoleCollapsed = !_consoleCollapsed;
        var targetHeight = _consoleCollapsed ? 0.0 : 138.0;
        var fromHeight = ConsoleBodyContainer.ActualHeight > 0 || _consoleCollapsed
            ? ConsoleBodyContainer.ActualHeight
            : 138.0;
        FluentMotion.AnimateHeight(ConsoleBodyContainer, fromHeight, targetHeight, 260);
        ConsoleCollapseIcon.Text = _consoleCollapsed ? "\uE70E" : "\uE70D";
        ConsoleCollapseLabel.Text = _consoleCollapsed ? "展开日志" : "收起日志";
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void MaximizeWindow_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateMaximizeGlyph()
    {
        if (MaximizeIcon is not null)
            MaximizeIcon.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    private void Ipas_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateIpaVaultChrome();

    private void UpdateIpaVaultChrome()
    {
        if (IpaCountBadge is not null)
            IpaCountBadge.Text = _ipas.Count.ToString();
        if (IpaEmptyHint is not null)
            IpaEmptyHint.Visibility = _ipas.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Any(f => f.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase)))
        {
            e.Effects = DragDropEffects.Copy;
            if (DragDropOverlay.Visibility != Visibility.Visible)
            {
                DragDropOverlay.Visibility = Visibility.Visible;
                DragDropOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)));
            }
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e) => HideDragOverlay();

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        HideDragOverlay();
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] files)
            return;

        var ipaFiles = files.Where(f => f.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (ipaFiles.Length > 0)
            await ImportIpaFilesAsync(ipaFiles);
    }

    private void HideDragOverlay()
    {
        if (DragDropOverlay.Visibility != Visibility.Visible)
            return;
        var anim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(140));
        anim.Completed += (_, _) => DragDropOverlay.Visibility = Visibility.Collapsed;
        DragDropOverlay.BeginAnimation(OpacityProperty, anim);
    }

    #endregion

    private async void ImportIpa_Click(object sender, RoutedEventArgs args)
    {
        var dialog = new OpenFileDialog { Title = "导入目标或已脱壳 IPA", Filter = "IPA (*.ipa)|*.ipa", Multiselect = true };
        if (dialog.ShowDialog(this) != true)
            return;
        await ImportIpaFilesAsync(dialog.FileNames);
    }

    private async Task ImportIpaFilesAsync(IEnumerable<string> paths)
    {
        if (_cancellation is not null)
            return;
        _cancellation = new CancellationTokenSource();
        SetBusy(true, "校验并导入 IPA");
        try
        {
            foreach (var path in paths)
            {
                if (_ipas.Any(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)))
                    continue;
                await new IpaInspector().InspectAsync(path, _cancellation.Token);
                _ipas.Add(new IpaRow(path));
            }
            if (_ipas.Count > 0)
                IpaList.SelectedIndex = _ipas.Count - 1;
            SaveSettings();
            FooterStatus.Text = "IPA 已导入。归档结构有效；加密状态请在“注入与校验”页检查。";
        }
        catch (OperationCanceledException) { FooterStatus.Text = "导入已取消。"; }
        catch (Exception exception) { ReportError(exception); }
        finally { EndBusy(); }
    }

    private void RemoveIpa_Click(object sender, RoutedEventArgs args)
    {
        if (IpaList.SelectedItem is IpaRow row)
            _ipas.Remove(row);
        SaveSettings();
    }

    private void IpaList_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (SelectedTargetText is not null)
            SelectedTargetText.Text = (IpaList.SelectedItem as IpaRow)?.Path ?? "请先导入并选择 IPA";
    }

    private string SelectedInput() => (IpaList.SelectedItem as IpaRow)?.Path ?? throw new InvalidOperationException("请先从左侧选择 IPA。");

    private Dictionary<string, string> Parameters() => new() { ["python"] = PythonPath.Text.Trim() };

    private async void BuildCarrier_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var parameters = Parameters();
            parameters["input"] = SelectedInput();
            parameters["keepExtensions"] = (CarrierKeepExtensions.IsChecked == true).ToString();
            await CreateTaskAsync("carrier", "生成 Carrier", parameters);
        }
        catch (Exception exception) { ReportError(exception); }
    }

    private void AddDylib_Click(object sender, RoutedEventArgs args)
    {
        var dialog = new OpenFileDialog { Filter = "iOS dylib (*.dylib)|*.dylib", Multiselect = true };
        if (dialog.ShowDialog(this) == true)
            foreach (var path in dialog.FileNames.Where(path => !_dylibs.Contains(path)))
                _dylibs.Add(path);
        SaveSettings();
    }

    private void RemoveDylib_Click(object sender, RoutedEventArgs args)
    {
        if (DylibList.SelectedItem is string path)
            _dylibs.Remove(path);
        SaveSettings();
    }

    private async void ValidateIpa_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var parameters = Parameters();
            parameters["input"] = SelectedInput();
            await CreateTaskAsync("validate", "Mach-O 全架构校验", parameters);
        }
        catch (Exception exception) { ReportError(exception); }
    }

    private async void InjectIpa_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            if (_dylibs.Count == 0)
                throw new InvalidOperationException("请先添加 dylib，或在调试页下载 Frida Gadget。");
            var parameters = Parameters();
            parameters["input"] = SelectedInput();
            parameters["libraries"] = JsonSerializer.Serialize(_dylibs);
            parameters["runtime"] = (IncludeRuntime.IsChecked == true).ToString();
            parameters["keepExtensions"] = (KeepExtensions.IsChecked == true).ToString();
            parameters["compatibility"] = SelectedTag(Compatibility);
            await CreateTaskAsync("inject", "生成未签名注入 IPA", parameters);
        }
        catch (Exception exception) { ReportError(exception); }
    }

    private async Task CreateTaskAsync(string kind, string title, Dictionary<string, string> parameters)
    {
        if (_cancellation is not null)
            return;
        var task = _store.Create(kind, title, parameters);
        _tasks.Insert(0, task);
        HistoryList.SelectedItem = task;
        await RunTaskAsync(task);
    }

    private async Task RunTaskAsync(WorkTask task)
    {
        if (_cancellation is not null)
            return;
        _cancellation = new CancellationTokenSource();
        _activeTask = task;
        var token = _cancellation.Token;
        SetBusy(true, task.Title);
        OperationLog.Clear();
        try
        {
            SaveSettings();
            var parameters = task.Parameters;
            var inputs = new List<string> { typeof(CarrierIpaBuilder).Assembly.Location };
            foreach (var key in new[] { "input", "localBinary", "script" })
                if (parameters.TryGetValue(key, out var path) && !string.IsNullOrWhiteSpace(path))
                    inputs.Add(path);
            if (task.Kind == "carrier")
                inputs.Add(TemplatePath);
            if (task.Kind == "inject")
            {
                inputs.AddRange(JsonSerializer.Deserialize<string[]>(parameters["libraries"])!);
                inputs.Add(AgentScript("macho.py"));
                inputs.Add(AgentScript("ipa_tools.py"));
                if (bool.Parse(parameters["runtime"]))
                    inputs.AddRange(Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "assets", "InjectionRuntime"), "*.dylib"));
            }
            if (task.Kind is "validate" or "pull")
            {
                inputs.Add(AgentScript("ipa_tools.py"));
                inputs.Add(AgentScript("macho.py"));
            }
            await _store.BeginAsync(task, inputs, token);
            switch (task.Kind)
            {
                case "carrier":
                    var carrier = _store.Output(task, "carrier-unsigned.ipa");
                    await _store.StageAsync(task, "嵌入目标 IPA", [carrier], async cancellation =>
                    {
                        var result = await Task.Run(() => new CarrierIpaBuilder().BuildAsync(TemplatePath, parameters["input"],
                            carrier, bool.Parse(parameters["keepExtensions"]), cancellation), cancellation);
                        _store.Log(task, $"嵌入 {result.EmbeddedAppName}，新增 SINF {result.ReplicatedSinfPaths} 处；Watch 已排除。");
                    }, token);
                    var carrierReport = _store.Output(task, "carrier-report.json");
                    await _store.StageAsync(task, "检查生成归档", [carrierReport], async cancellation =>
                    {
                        var inspection = await new IpaInspector().InspectAsync(carrier, cancellation);
                        await WriteJsonAsync(carrierReport, inspection, cancellation);
                    }, token);
                    LastOutput.Text = carrier;
                    _store.Log(task, "已生成未签名 Carrier；请手动签名安装。该归档仍携带加密的目标，不代表完成解密。");
                    break;
                case "validate":
                    await ValidateStageAsync(task, parameters["input"], "validation.json", token);
                    break;
                case "inject":
                    await ValidateStageAsync(task, parameters["input"], "input-validation.json", token);
                    var injected = _store.Output(task, "injected-unsigned.ipa");
                    var injectionReport = _store.Output(task, "injection.json");
                    await _store.StageAsync(task, "注入与依赖重定位", [injected, injectionReport], async cancellation =>
                    {
                        var request = new
                        {
                            operation = "inject", input = parameters["input"], output = injected, report = injectionReport,
                            libraries = JsonSerializer.Deserialize<string[]>(parameters["libraries"]),
                            runtime = bool.Parse(parameters["runtime"]), compatibility = parameters["compatibility"],
                            keepExtensions = bool.Parse(parameters["keepExtensions"])
                        };
                        await RunScriptAsync(task, "ipa_tools.py", "inject", request, cancellation);
                    }, token);
                    await ValidateStageAsync(task, injected, "output-validation.json", token);
                    LastOutput.Text = injected;
                    _store.Log(task, "已生成未签名注入 IPA。请用签名工具递归签名 App、Extension 和动态库。");
                    break;
                case "devices":
                    await using (var agent = NewAgent(task))
                    {
                        var health = await agent.GetHealthAsync(token);
                        var devices = await agent.ListDevicesAsync(token);
                        DeviceList.ItemsSource = devices;
                        if (devices.Count > 0)
                            DeviceList.SelectedIndex = 0;
                        DeviceStatusText.Text = $"{devices.Count} 台设备 · pymobiledevice3 {health.Pymobiledevice3Version}";
                        _store.Log(task, DeviceStatusText.Text);
                        var deviceReport = _store.Output(task, "devices.json");
                        await WriteJsonAsync(deviceReport, new { health, devices }, token);
                        task.Outputs.Add(deviceReport);
                    }
                    break;
                case "apps":
                case "debug-apps":
                    await using (var agent = NewAgent(task))
                    {
                        var forDebug = task.Kind == "debug-apps";
                        var apps = await agent.ListAppsAsync(parameters["udid"], includeSystem: forDebug, cancellationToken: token);
                        if (forDebug)
                            ShowDebugApps(apps);
                        else
                            ShowInstalledApps(apps);
                        var appsReport = _store.Output(task, "installed-apps.json");
                        await WriteJsonAsync(appsReport, apps, token);
                        task.Outputs.Add(appsReport);
                        _store.Log(task, forDebug ? DebugAppsStatus.Text :
                            $"读取 {apps.Count} 个已安装 App。Carrier Bundle ID：{CarrierBundleId.Text}；请核对后启动导出。");
                    }
                    break;
                case "install":
                case "launch":
                case "push":
                case "pull":
                case "exports":
                    await RunDeviceTaskAsync(task, token);
                    break;
                case "discover":
                    var environmentReport = _store.Output(task, "environments.json");
                    await RunScriptAsync(task, "debug_tools.py", "discover", new { operation = "discover", report = environmentReport }, token);
                    task.Outputs.Add(environmentReport);
                    var environments = JsonSerializer.Deserialize<List<DebugEnvironment>>(await File.ReadAllTextAsync(environmentReport, token), JsonOptions)!;
                    DebugEnvironments.ItemsSource = environments;
                    _store.Log(task, environments.Count == 0 ? "未发现调试器。可安装后再发现，或直接选择 exe。" : $"发现 {environments.Count} 个环境。");
                    break;
                case "gadget":
                    var gadgetReport = _store.Output(task, "gadget.json");
                    await _store.StageAsync(task, "下载匹配的官方 Gadget", [], async cancellation =>
                    {
                        await RunScriptAsync(task, "debug_tools.py", "gadget", new
                        {
                            operation = "gadget", frida = parameters["executable"],
                            destination = Path.Combine(_store.Folder(task), "output"), report = gadgetReport
                        }, cancellation);
                    }, token);
                    task.Outputs.Add(gadgetReport);
                    using (var document = JsonDocument.Parse(await File.ReadAllTextAsync(gadgetReport, token)))
                    {
                        var gadgetPath = document.RootElement.GetProperty("path").GetString()!;
                        if (!File.Exists(gadgetPath))
                            throw new FileNotFoundException("Gadget 文件已移走，请重新下载。", gadgetPath);
                        if (!_dylibs.Contains(gadgetPath))
                            _dylibs.Add(gadgetPath);
                        task.Outputs.Add(gadgetPath);
                    }
                    break;
                case "debug":
                    var sessionPath = Path.Combine(_store.Folder(task), "session.json");
                    if (!task.Outputs.Contains(sessionPath))
                        task.Outputs.Add(sessionPath);
                    task.Stage = "交互调试会话";
                    _store.Save(task);
                    var sessionRequest = new
                    {
                        tool = parameters["tool"], mode = parameters["mode"], executable = parameters["executable"],
                        udid = parameters["udid"], bundleId = parameters["bundleId"], transport = parameters["transport"],
                        localBinary = parameters.GetValueOrDefault("localBinary", ""), script = parameters.GetValueOrDefault("script", ""),
                        environment = JsonSerializer.Deserialize<Dictionary<string, string>>(parameters["environment"]),
                        gadgetCache = Path.Combine(StateDirectory, "frida-cache"),
                        sessionDirectory = _store.Folder(task)
                    };
                    await RunScriptAsync(task, "debug_session.py", "session", sessionRequest, token,
                        parameters["tool"] == "lldb" ? "process detach\nquit" : "quit");
                    _store.Log(task, "调试器进程已结束。连接与命令结果见完整会话日志。");
                    break;
                default:
                    throw new InvalidOperationException("未知任务类型：" + task.Kind);
            }
            _store.Finish(task, WorkState.Completed);
            FooterStatus.Text = $"完成：{task.Title} · {_store.Folder(task)}";
        }
        catch (OperationCanceledException)
        {
            _store.Finish(task, WorkState.Cancelled, "用户已取消。已完成且 SHA-256 一致的文件阶段可恢复；设备副作用请按实际设备状态处理。");
            FooterStatus.Text = "任务已取消。";
        }
        catch (Exception exception)
        {
            _store.Log(task, exception.ToString());
            _store.Finish(task, WorkState.Failed, exception.Message);
            ShowErrorStatus(exception);
        }
        finally
        {
            try
            {
                foreach (var partial in Directory.EnumerateFiles(_store.Folder(task), "*.partial", SearchOption.AllDirectories))
                    File.Delete(partial);
                SaveSettings();
                HistoryList.Items.Refresh();
                ShowTask(task);
            }
            catch (Exception exception) { ReportError(exception); }
            finally { EndBusy(); }
        }
    }

    private async Task ValidateStageAsync(WorkTask task, string input, string reportName, CancellationToken token)
    {
        var report = _store.Output(task, reportName);
        await _store.StageAsync(task, "全架构校验 " + reportName, [report], async cancellation =>
        {
            var code = await RunScriptAsync(task, "ipa_tools.py", reportName, new { operation = "validate", input, report }, cancellation, acceptValidationFailure: true);
            if (File.Exists(report))
            {
                if (!task.Outputs.Contains(report))
                    task.Outputs.Add(report);
                ShowValidation(report);
            }
            if (code != 0)
                throw new InvalidDataException("Mach-O 校验未通过；加密切片或损坏详情已保存在 " + report);
        }, token);
        ShowValidation(report);
    }

    private async Task<int> RunScriptAsync(WorkTask task, string script, string name, object request,
        CancellationToken token, string? exitCommands = null, bool acceptValidationFailure = false)
    {
        var requestPath = Path.Combine(_store.Folder(task), name + ".request.json");
        await WriteJsonAsync(requestPath, request, token);
        var code = await _runner.RunAsync(task.Parameters["python"], AgentScript(script), requestPath,
            text => _store.Log(task, text.TrimEnd()), token, exitCommands);
        if (code != 0 && !(acceptValidationFailure && code == 2))
            throw new InvalidOperationException($"{script} 退出码 {code}；具体原因见任务日志。");
        return code;
    }

    private static Task WriteJsonAsync(string path, object value, CancellationToken token) =>
        File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, JsonOptions), token);

    private DeviceAgentClient NewAgent(WorkTask task) => new(task.Parameters["python"]) { Log = text => _store.Log(task, text) };

    private async Task RunDeviceTaskAsync(WorkTask task, CancellationToken token)
    {
        var parameters = task.Parameters;
        await using var agent = NewAgent(task);
        var udid = parameters["udid"];
        var bundle = parameters.GetValueOrDefault("bundleId", "");
        switch (task.Kind)
        {
            case "install":
                _store.Log(task, "安装手动选择的已签名 IPA：" + parameters["input"]);
                await agent.InstallAsync(udid, parameters["input"], token);
                break;
            case "launch":
                await agent.LaunchAsync(udid, bundle, new Dictionary<string, string> { ["FPD_AUTORUN"] = "export", ["FPD_EXIT"] = "1" }, token);
                _store.Log(task, "设备启动请求已返回；解密完成需看设备日志并拉取结果校验。");
                break;
            case "push":
                var filename = Path.GetFileName(parameters["input"]);
                await agent.PushDocumentAsync(udid, bundle, "Documents/" + filename, parameters["input"], token);
                await agent.LaunchAsync(udid, bundle, new Dictionary<string, string>
                {
                    ["FPD_AUTORUN"] = "ipa", ["FPD_INPUT"] = filename, ["FPD_EXIT"] = "1"
                }, token);
                break;
            case "exports":
                await LoadExportFilesAsync(agent, task, token);
                break;
            case "pull":
                var selectedExport = await LoadExportFilesAsync(agent, task, token);
                if (selectedExport is null)
                    throw new InvalidOperationException(OutputFileName.Items.Count == 0
                        ? "手机尚未发现可拉取的 IPA。请等待 Carrier 完成导出，再读取导出文件；若持续为空，请查看手机上的导出日志。"
                        : "手机上有多个导出 IPA，请从“手机已导出的 IPA”列表选择后再拉取。");
                parameters["filename"] = selectedExport;
                _store.Save(task);
                var output = _store.Output(task, parameters["filename"]);
                await _store.StageAsync(task, "拉取设备结果", [output], async cancellation =>
                {
                    await agent.PullDocumentAsync(udid, bundle, "Documents/Decrypted/" + parameters["filename"], output, cancellation);
                }, token);
                await ValidateStageAsync(task, output, "validation.json", token);
                LastOutput.Text = output;
                break;
        }
    }

    private async Task<string?> LoadExportFilesAsync(DeviceAgentClient agent, WorkTask task, CancellationToken token)
    {
        var parameters = task.Parameters;
        var files = await agent.ListExportFilesAsync(parameters["udid"], parameters["bundleId"], token);
        var selected = ShowExportFiles(files, parameters.GetValueOrDefault("filename"));
        var report = _store.Output(task, "export-files.json");
        await WriteJsonAsync(report, files, token);
        if (!task.Outputs.Contains(report))
            task.Outputs.Add(report);
        _store.Log(task, ExportFilesStatus.Text);
        return selected;
    }

    private string? ShowExportFiles(IReadOnlyList<string> files, string? preferred)
    {
        var names = files.Where(name => Path.GetFileName(name) == name &&
            name.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase) &&
            name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0).Order(StringComparer.Ordinal).ToArray();
        OutputFileName.ItemsSource = names;
        var selected = names.Contains(preferred) ? preferred : names.Length == 1 ? names[0] : null;
        OutputFileName.SelectedItem = selected;
        ExportFilesStatus.Text = names.Length == 0 ? "未发现导出 IPA，请等待手机完成导出后刷新。" :
            selected is null ? $"发现 {names.Length} 个 IPA，请选择要拉取的文件。" :
            selected.Contains("-PARTIAL", StringComparison.OrdinalIgnoreCase) ? $"{selected} 是部分导出，可能仍有加密切片；拉取后会校验。" :
            $"将拉取 {selected}，完成后校验全部架构。";
        return selected;
    }

    private Dictionary<string, string> DeviceParameters(bool requireBundle = true)
    {
        var parameters = Parameters();
        parameters["udid"] = (DeviceList.SelectedItem as DeviceInfo)?.Udid ?? DebugUdid.Text.Trim();
        if (!Regex.IsMatch(parameters["udid"], @"^[A-Za-z0-9-]+$"))
            throw new InvalidOperationException("请刷新并选择设备，或填写调试页 UDID。");
        parameters["bundleId"] = CarrierBundleId.Text.Trim();
        if (requireBundle && !BundleIdPattern.IsMatch(parameters["bundleId"]))
            throw new InvalidOperationException("请填写签名后实际安装的 Carrier Bundle ID。");
        return parameters;
    }

    private async void RefreshDevices_Click(object sender, RoutedEventArgs args) => await CreateTaskAsync("devices", "刷新设备", Parameters());

    private async void RefreshInstalledApps_Click(object sender, RoutedEventArgs args)
    {
        try { await CreateTaskAsync("apps", "读取已安装 App", DeviceParameters(requireBundle: false)); }
        catch (Exception exception) { ReportError(exception); }
    }

    private void ShowInstalledApps(IReadOnlyList<InstalledAppInfo> apps)
    {
        var current = CarrierBundleId.Text;
        CarrierBundleId.ItemsSource = apps.Select(app => app.BundleId).ToArray();
        var carriers = apps.Where(app => app.BundleId == "dev.unfairplayed.helper" ||
            app.BundleId.StartsWith("dev.unfairplayed.helper.", StringComparison.Ordinal) ||
            app.DisplayName.StartsWith("Unfairplayed", StringComparison.OrdinalIgnoreCase)).ToArray();
        CarrierBundleId.Text = apps.Any(app => app.BundleId == current) ? current :
            carriers.Length == 1 ? carriers[0].BundleId : "";
    }

    private async void RefreshDebugApps_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var parameters = Parameters();
            parameters["udid"] = DebugUdid.Text.Trim();
            if (!Regex.IsMatch(parameters["udid"], @"^[A-Za-z0-9-]+$"))
                throw new InvalidOperationException("请填写调试设备 UDID，或在 Carrier 页刷新并选择设备。");
            await CreateTaskAsync("debug-apps", "获取手机全部 App", parameters);
        }
        catch (Exception exception) { ReportError(exception); }
    }

    private void ShowDebugApps(IReadOnlyList<InstalledAppInfo> apps)
    {
        var current = DebugBundleId.Text;
        DebugBundleId.ItemsSource = apps.OrderBy(app => app.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(app => app.BundleId, StringComparer.Ordinal).ToArray();
        DebugBundleId.SelectedItem = apps.FirstOrDefault(app => app.BundleId == current);
        DebugBundleId.Text = current;
        DebugAppsStatus.Text = apps.Count == 0 ? "手机未返回已安装 App。请确认设备连接后重新获取。" :
            $"已读取 {apps.Count} 个 App（含系统 App），展开列表选择目标；能否调试取决于目标签名权限。";
    }

    private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (DeviceList.SelectedItem is DeviceInfo device)
            DebugUdid.Text = device.Udid;
    }

    private async void InstallCarrier_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var parameters = DeviceParameters(requireBundle: false);
            var dialog = new OpenFileDialog { Title = "选择已手动签名的 IPA", Filter = "Signed IPA (*.ipa)|*.ipa" };
            if (dialog.ShowDialog(this) != true)
                return;
            parameters["input"] = dialog.FileName;
            await CreateTaskAsync("install", "安装已签名 IPA", parameters);
        }
        catch (Exception exception) { ReportError(exception); }
    }

    private async void LaunchExport_Click(object sender, RoutedEventArgs args)
    {
        try { await CreateTaskAsync("launch", "启动设备导出", DeviceParameters()); }
        catch (Exception exception) { ReportError(exception); }
    }

    private async void PushTarget_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var parameters = DeviceParameters();
            parameters["input"] = SelectedInput();
            await CreateTaskAsync("push", "外部 IPA 实验处理", parameters);
        }
        catch (Exception exception) { ReportError(exception); }
    }

    private async void PullExport_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var parameters = DeviceParameters();
            parameters["filename"] = OutputFileName.SelectedItem as string ?? "";
            await CreateTaskAsync("pull", "拉取并校验设备 IPA", parameters);
        }
        catch (Exception exception) { ReportError(exception); }
    }

    private async void RefreshExportFiles_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var parameters = DeviceParameters();
            parameters["filename"] = OutputFileName.SelectedItem as string ?? "";
            await CreateTaskAsync("exports", "读取手机导出文件", parameters);
        }
        catch (Exception exception) { ReportError(exception); }
    }

    private static string SelectedTag(ComboBox control) => (control.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

    private void DebugTool_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (DebugMode is null)
            return;
        DebugMode.ItemsSource = SelectedTag(DebugTool) == "frida" ? new[] { "attach", "spawn" } : new[] { "attach", "launch" };
        DebugMode.SelectedIndex = 0;
        if (SelectedTag(DebugTool) == "frida" && DebugTransport is not null)
            DebugTransport.SelectedIndex = 0;
    }

    private async void DiscoverTools_Click(object sender, RoutedEventArgs args) => await CreateTaskAsync("discover", "发现调试环境", Parameters());

    private void DebugEnvironments_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (DebugEnvironments.SelectedItem is not DebugEnvironment environment)
            return;
        DebugTool.SelectedIndex = environment.Kind == "frida" ? 1 : 0;
        DebuggerPath.Text = environment.Path;
        FooterStatus.Text = environment.Available ? environment.Name : environment.Error;
    }

    private void PickDebugger_Click(object sender, RoutedEventArgs args) => PickExecutable(DebuggerPath);
    private void PickPython_Click(object sender, RoutedEventArgs args) => PickExecutable(PythonPath);

    private void PickExecutable(TextBox field)
    {
        var dialog = new OpenFileDialog { Filter = "Executable (*.exe)|*.exe", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true)
            field.Text = dialog.FileName;
        SaveSettings();
    }

    private async void PrepareGadget_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            if (SelectedTag(DebugTool) != "frida")
                throw new InvalidOperationException("先选择 Frida 环境，再下载匹配的 Gadget。");
            var parameters = Parameters();
            parameters["executable"] = DebuggerPath.Text.Trim();
            await CreateTaskAsync("gadget", "准备官方 Frida Gadget", parameters);
        }
        catch (Exception exception) { ReportError(exception); }
    }

    private async void StartDebug_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var parameters = Parameters();
            parameters["tool"] = SelectedTag(DebugTool);
            parameters["mode"] = DebugMode.SelectedItem?.ToString() ?? "attach";
            parameters["transport"] = SelectedTag(DebugTransport);
            parameters["executable"] = DebuggerPath.Text.Trim();
            parameters["udid"] = DebugUdid.Text.Trim();
            parameters["bundleId"] = DebugBundleId.Text.Trim();
            parameters["localBinary"] = LocalBinaryPath.Text.Trim();
            parameters["script"] = FridaScriptPath.Text.Trim();
            var environment = new Dictionary<string, string>();
            foreach (var line in LaunchEnvironment.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = line.TrimEnd('\r').Split('=', 2);
                if (pair.Length != 2 || pair[0].Length == 0)
                    throw new InvalidOperationException("环境变量格式必须为 NAME=VALUE。");
                environment[pair[0]] = pair[1];
            }
            parameters["environment"] = JsonSerializer.Serialize(environment);
            if (!BundleIdPattern.IsMatch(parameters["bundleId"]) || !File.Exists(parameters["executable"]))
                throw new InvalidOperationException("请填写实际安装的 Bundle ID，并选择可用的调试器 exe。");
            await CreateTaskAsync("debug", $"{parameters["tool"]} {parameters["mode"]} · {parameters["bundleId"]}", parameters);
        }
        catch (Exception exception) { ReportError(exception); }
    }

    private async void SendCommand_Click(object sender, RoutedEventArgs args) => await SendCommandAsync();

    private async void DebugCommand_KeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter)
            return;
        args.Handled = true;
        await SendCommandAsync();
    }

    private async Task SendCommandAsync()
    {
        try
        {
            if (_activeTask?.Kind != "debug" || !_runner.IsRunning)
                return;
            var command = DebugCommand.Text;
            _store.Log(_activeTask, "> " + command);
            await _runner.SendAsync(command);
            DebugCommand.Clear();
        }
        catch (Exception exception) { ReportError(exception); }
    }

    private void CancelTask_Click(object sender, RoutedEventArgs args) => _cancellation?.Cancel();

    private async void RetryTask_Click(object sender, RoutedEventArgs args)
    {
        if (HistoryList.SelectedItem is not WorkTask task || _cancellation is not null)
            return;
        if (task.Kind is "debug" or "install" or "launch" or "push")
        {
            FooterStatus.Text = "该任务包含设备操作；请恢复调试参数或从对应页面手动发起新任务，避免重复安装或重启。";
            return;
        }
        await RunTaskAsync(task);
    }

    private void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (HistoryList.SelectedItem is not WorkTask task)
            return;
        ShowTask(task);
        if (_activeTask is null)
        {
            var path = Path.Combine(_store.Folder(task), "task.log");
            if (File.Exists(path))
            {
                OperationLog.Text = ReadLogTail(path);
                OperationLog.ScrollToEnd();
            }
        }
    }

    private void ShowTask(WorkTask task) => TaskDetails.Text =
        $"{task.State} · 第 {task.Attempt} 次执行\n{task.Error}\n{_store.Folder(task)}\n" + string.Join("\n", task.Outputs);

    private void RestoreSession_Click(object sender, RoutedEventArgs args)
    {
        if (_cancellation is not null || HistoryList.SelectedItem is not WorkTask { Kind: "debug" } task)
            return;
        var parameters = task.Parameters;
        DebugTool.SelectedIndex = parameters["tool"] == "frida" ? 1 : 0;
        DebugMode.SelectedItem = parameters["mode"];
        DebugTransport.SelectedIndex = parameters["transport"] == "wifi" ? 1 : 0;
        DebuggerPath.Text = parameters["executable"];
        PythonPath.Text = parameters["python"];
        DebugUdid.Text = parameters["udid"];
        DebugBundleId.Text = parameters["bundleId"];
        LocalBinaryPath.Text = parameters.GetValueOrDefault("localBinary", "");
        FridaScriptPath.Text = parameters.GetValueOrDefault("script", "");
        LaunchEnvironment.Text = string.Join("\n", JsonSerializer.Deserialize<Dictionary<string, string>>(parameters["environment"])!.Select(pair => $"{pair.Key}={pair.Value}"));
        WorkTabs.SelectedIndex = 2;
        FooterStatus.Text = "已恢复会话参数；点击开始会创建新会话，重新确认设备 PID。";
    }

    private void OpenRoot_Click(object sender, RoutedEventArgs args) => OpenFolder(_store.Root);
    private void OpenTask_Click(object sender, RoutedEventArgs args)
    {
        if (HistoryList.SelectedItem is WorkTask task)
            OpenFolder(_store.Folder(task));
    }

    private static void OpenFolder(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    private void ExportLog_Click(object sender, RoutedEventArgs args)
    {
        if (HistoryList.SelectedItem is not WorkTask task)
            return;
        var dialog = new SaveFileDialog { FileName = task.Id + ".log", Filter = "完整任务日志 (*.log)|*.log" };
        if (dialog.ShowDialog(this) == true)
        {
            try { File.Copy(Path.Combine(_store.Folder(task), "task.log"), dialog.FileName, overwrite: true); }
            catch (Exception exception) { ReportError(exception); }
        }
    }

    private void ShowValidation(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var report = document.RootElement;
        var rows = new List<ValidationRow>();
        foreach (var entry in report.GetProperty("files").EnumerateArray())
            foreach (var slice in entry.GetProperty("slices").EnumerateArray())
                rows.Add(new ValidationRow(entry.GetProperty("path").GetString()!, slice.GetProperty("architecture").GetString()!,
                    string.Join(",", slice.GetProperty("encryption").EnumerateArray().Select(value => value.GetProperty("cryptid").GetInt32().ToString())), entry.GetProperty("state").GetString()!));
        ValidationResults.ItemsSource = rows;
        ValidationSummary.Text = $"状态 {report.GetProperty("status").GetString()} · {report.GetProperty("sliceCount")} 个切片 · {report.GetProperty("encryptedSlices")} 个加密切片\n" +
            string.Join("\n", report.GetProperty("errors").EnumerateArray().Select(error => error.GetString())) + "\n" + report.GetProperty("note").GetString();
    }

    private void SetBusy(bool busy, string? statusTitle = null)
    {
        InputPanel.IsEnabled = CarrierPanel.IsEnabled = InjectionPanel.IsEnabled = DebugPanel.IsEnabled = !busy;
        RetryButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        SendCommandButton.IsEnabled = busy && _activeTask?.Kind == "debug";

        if (TitleBusyPill is not null)
        {
            if (busy)
            {
                TitleBusyText.Text = statusTitle ?? "任务执行中…";
                TitleBusyPill.Visibility = Visibility.Visible;
                TitleBusyPill.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
                FluentMotion.StartPulse(BusyPulseDot, BusyPulseRing);
            }
            else
            {
                FluentMotion.StopPulse(BusyPulseDot, BusyPulseRing);
                TitleBusyPill.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void EndBusy()
    {
        _activeTask = null;
        _cancellation?.Dispose();
        _cancellation = null;
        SetBusy(false);
        if (_closeRequested)
            Close();
    }

    private void AppendLog(string message)
    {
        OperationLog.AppendText(message + Environment.NewLine);
        if (OperationLog.Text.Length > 120000)
            OperationLog.Text = OperationLog.Text[^100000..];
        OperationLog.ScrollToEnd();
    }

    private static string ReadLogTail(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length > 150000)
            stream.Seek(-150000, SeekOrigin.End);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void ReportError(Exception exception)
    {
        ShowErrorStatus(exception);
        AppendLog(exception.Message);
        File.AppendAllText(Path.Combine(StateDirectory, "app.log"), $"{DateTimeOffset.Now:O} {exception}\n");
    }

    private void ShowErrorStatus(Exception exception)
    {
        var summary = Regex.Replace(exception.Message, @"\s+", " ").Trim();
        if (summary.Length > 240)
            summary = summary[..240] + "…";
        FooterStatus.Text = $"操作失败：{summary}（完整错误见日志）";
    }

    private void SaveSettings()
    {
        var state = new SavedState(_ipas.Select(item => item.Path).ToArray(), _dylibs.ToArray(), PythonPath.Text,
            DebuggerPath.Text, DebugUdid.Text, DebugBundleId.Text, CarrierBundleId.Text, SelectedTag(DebugTool),
            ThemeManager.CurrentMode.ToString());
        var path = Path.Combine(StateDirectory, "workspace.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(state, JsonOptions));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private void LoadSettings()
    {
        var path = Path.Combine(StateDirectory, "workspace.json");
        if (!File.Exists(path))
            return;
        var state = JsonSerializer.Deserialize<SavedState>(File.ReadAllText(path), JsonOptions);
        if (state is null)
            return;
        foreach (var item in state.Ipas)
            _ipas.Add(new IpaRow(item));
        foreach (var item in state.Libraries)
            _dylibs.Add(item);
        PythonPath.Text = state.Python;
        DebuggerPath.Text = state.Debugger;
        DebugUdid.Text = state.Udid;
        DebugBundleId.Text = state.BundleId;
        CarrierBundleId.Text = state.CarrierBundleId;
        DebugTool.SelectedIndex = state.Tool == "frida" ? 1 : 0;
        if (!string.IsNullOrWhiteSpace(state.ThemeMode) && Enum.TryParse<AppThemeMode>(state.ThemeMode, true, out var parsedMode))
            ThemeManager.SwitchTheme(parsedMode, this);
    }

    private void Window_Closing(object? sender, CancelEventArgs args)
    {
        if (_cancellation is null)
            return;
        args.Cancel = true;
        _closeRequested = true;
        _cancellation.Cancel();
    }

    private void Window_Closed(object? sender, EventArgs args) => SaveSettings();

    private sealed record IpaRow(string Path) { public string Name => System.IO.Path.GetFileNameWithoutExtension(Path); }
    private sealed record ValidationRow(string Path, string Architecture, string Cryptid, string State);
    private sealed record DebugEnvironment(string Kind, string Path, string Name, bool Available, string? Error);
    private sealed record SavedState(string[] Ipas, string[] Libraries, string Python, string Debugger, string Udid,
        string BundleId, string CarrierBundleId, string Tool, string? ThemeMode = null);
}
