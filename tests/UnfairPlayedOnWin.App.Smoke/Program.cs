using System.Collections;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using UnfairPlayedOnWin.App;
using UnfairPlayedOnWin.Core;

internal static class Program
{
    [STAThread]
    private static int Main(string[] arguments)
    {
        if (arguments.Length != 2)
            throw new ArgumentException("Arguments: encrypted-sample.ipa|--device-errors|--debug-apps output-directory");
        var output = Path.GetFullPath(arguments[1]);
        Directory.CreateDirectory(output);
        Environment.SetEnvironmentVariable("UNFAIRPLAYED_STATE_DIRECTORY", Path.Combine(output, "state"));
        Environment.SetEnvironmentVariable("UNFAIRPLAYED_TASK_ROOT", Path.Combine(output, "tasks"));
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                if (arguments[0] == "--debug-apps")
                {
                    await CheckDebugAppsAsync(output);
                    Console.WriteLine("WPF smoke: debug app listing, exact Bundle ID selection, manual entry and saved selection passed.");
                }
                else if (arguments[0] == "--device-errors")
                {
                    await CheckDeviceErrorsAsync(output);
                    Console.WriteLine("WPF smoke: installed Carrier and export selection, multiline error status, full log preservation, minimum-size layout passed.");
                }
                else
                {
                    await CheckAsync(Path.GetFullPath(arguments[0]), output);
                    Console.WriteLine("WPF smoke: build, cancellation, resume, validation, environment discovery, persistence, four page renders passed.");
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception);
                application.Shutdown(1);
            }
        });
        return application.Run();
    }

    private static async Task CheckDebugAppsAsync(string output)
    {
        var window = new MainWindow { Left = -30000, Top = -30000, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        ((TabControl)window.FindName("WorkTabs")).SelectedIndex = 2;
        var bundle = (ComboBox)window.FindName("DebugBundleId");
        Require(bundle.Items.Count == 0 && bundle.SelectedItem is null, "An unrequested debug target was selected");
        var udid = Environment.GetEnvironmentVariable("UNFAIRPLAYED_SMOKE_DEVICE_UDID");
        if (!string.IsNullOrWhiteSpace(udid))
        {
            ((TextBox)window.FindName("DebugUdid")).Text = udid;
            await ClickAndWaitAsync(window, "RefreshDebugApps_Click");
            Require(Tasks(window)[0].State == WorkState.Completed, "Device app lookup failed: " + Tasks(window)[0].Error);
            Require(Tasks(window)[0].Parameters["udid"] == udid, "App lookup used the wrong debug device");
            Require(bundle.Items.Count > 0, "No installed apps returned by device");
            Console.WriteLine($"Live device returned {bundle.Items.Count} installed apps.");
        }
        else
        {
            var appType = typeof(MainWindow).Assembly.GetType("UnfairPlayedOnWin.App.InstalledAppInfo")!;
            var apps = Array.CreateInstance(appType, 2);
            apps.SetValue(Activator.CreateInstance(appType, "dev.example.app.TEAM123456", "示例 App"), 0);
            apps.SetValue(Activator.CreateInstance(appType, "com.apple.mobilesafari", "Safari"), 1);
            typeof(MainWindow).GetMethod("ShowDebugApps", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [apps]);
        }
        Require(bundle.SelectedItem is null, "Reading apps should not silently choose a debug target");
        bundle.SelectedIndex = bundle.Items.Count - 1;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var selectedApp = bundle.SelectedItem ?? throw new InvalidOperationException("App selection failed");
        var selectedId = (string)selectedApp.GetType().GetProperty("BundleId")!.GetValue(selectedApp)!;
        Require(bundle.Text == selectedId, "Selection used the display name instead of the actual Bundle ID");
        typeof(MainWindow).GetMethod("ShowDebugApps", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [bundle.ItemsSource]);
        Require(bundle.Text == selectedId && bundle.SelectedItem is not null, "Refreshing apps discarded the selected Bundle ID");
        if (!string.IsNullOrWhiteSpace(udid))
        {
            Require(bundle.Items.Cast<object>().Any(item => ((string)item.GetType().GetProperty("BundleId")!.GetValue(item)!).StartsWith("com.apple.", StringComparison.Ordinal)), "System apps were missing from live device results");
            await ClickAndWaitAsync(window, "RefreshDebugApps_Click");
            Require(bundle.Text == selectedId, "Refreshing apps discarded the selected Bundle ID");
        }
        bundle.Text = "dev.example.manual";
        Require(bundle.Text == "dev.example.manual", "Manual Bundle ID entry failed");
        bundle.Text = selectedId;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var file = File.Create(Path.Combine(output, "debug-app-picker.png")))
            encoder.Save(file);
        window.Close();
        var restored = new MainWindow();
        Require(((ComboBox)restored.FindName("DebugBundleId")).Text == selectedId, "Saved Bundle ID was not restored");
        restored.Close();
    }


    private static async Task CheckDeviceErrorsAsync(string output)
    {
        var window = new MainWindow { Width = 1050, Height = 720, Left = -30000, Top = -30000,
            ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        var carrier = (ComboBox)window.FindName("CarrierBundleId");
        var appType = typeof(MainWindow).Assembly.GetType("UnfairPlayedOnWin.App.InstalledAppInfo")!;
        var apps = Array.CreateInstance(appType, 2);
        apps.SetValue(Activator.CreateInstance(appType, "dev.unfairplayed.helper.TEAM123456", "Unfairplayed"), 0);
        apps.SetValue(Activator.CreateInstance(appType, "dev.example.notes", "Notes"), 1);
        var showApps = typeof(MainWindow).GetMethod("ShowInstalledApps", BindingFlags.NonPublic | BindingFlags.Instance)!;
        carrier.Text = "dev.unfairplayed.helper";
        showApps.Invoke(window, [apps]);
        Require(carrier.Text == "dev.unfairplayed.helper.TEAM123456", "Signing suffix not selected");
        apps.SetValue(Activator.CreateInstance(appType, "dev.unfairplayed.helper.TEAM654321", "Unfairplayed"), 1);
        carrier.Text = "dev.unfairplayed.helper";
        showApps.Invoke(window, [apps]);
        Require(carrier.Text == "", "Ambiguous installed Carrier was silently selected");
        carrier.Text = "dev.unfairplayed.helper.TEAM654321";
        showApps.Invoke(window, [apps]);
        Require(carrier.Text == "dev.unfairplayed.helper.TEAM654321", "Explicit installed selection was replaced");
        var exports = (ComboBox)window.FindName("OutputFileName");
        var showExports = typeof(MainWindow).GetMethod("ShowExportFiles", BindingFlags.NonPublic | BindingFlags.Instance)!;
        showExports.Invoke(window, [new[] { "BlackmagicCam-decrypted.ipa", "notes.txt", "../bad.ipa" }, "App-decrypted.ipa"]);
        Require((string?)exports.SelectedItem == "BlackmagicCam-decrypted.ipa", "Placeholder did not resolve to the real exported filename");
        Require(exports.Items.Count == 1, "Non-IPA or invalid path offered as export");
        showExports.Invoke(window, [new[] { "First-decrypted.ipa", "Second-decrypted.ipa" }, "App-decrypted.ipa"]);
        Require(exports.SelectedItem is null, "Ambiguous export silently selected");
        showExports.Invoke(window, [new[] { "First-decrypted.ipa", "Second-decrypted.ipa" }, "Second-decrypted.ipa"]);
        Require((string?)exports.SelectedItem == "Second-decrypted.ipa", "Explicit export selection was replaced");
        showExports.Invoke(window, [Array.Empty<string>(), "Second-decrypted.ipa"]);
        Require(exports.SelectedItem is null && exports.Items.Count == 0, "Missing export was kept in the selector");
        showExports.Invoke(window, [new[] { "BlackmagicCam-PARTIAL.ipa" }, null]);
        Require(((TextBlock)window.FindName("ExportFilesStatus")).Text.Contains("部分导出"), "Partial export was not identified");
        var traceback = string.Join("\r\n", Enumerable.Repeat("Traceback: simulated device-service failure", 400)) +
            "\r\nDTXNsError: Failed to launch process with bundle identifier dev.unfairplayed.helper";
        var footer = (TextBlock)window.FindName("FooterStatus");
        var tabs = (TabControl)window.FindName("WorkTabs");
        footer.Text = traceback;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        Require(footer.ActualHeight <= 24 && tabs.ActualHeight >= 200, "Multiline footer collapsed the work pages");
        typeof(MainWindow).GetMethod("ReportError", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(window, [new InvalidOperationException(traceback)]);
        Require(!footer.Text.Contains('\n') && footer.Text.Length < 300, "Error status was not summarized");
        Require(((TextBox)window.FindName("OperationLog")).Text.Contains(traceback), "Full traceback missing from log view");
        Require(File.ReadAllText(Path.Combine(output, "state", "app.log")).Contains(traceback), "Full traceback missing on disk");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var file = File.Create(Path.Combine(output, "device-error-layout.png")))
            encoder.Save(file);
        window.Close();
    }

    private static async Task CheckAsync(string sample, string output)
    {
        var window = new MainWindow { Left = -30000, Top = -30000, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        var input = (ListBox)window.FindName("IpaList");
        var rowType = typeof(MainWindow).GetNestedType("IpaRow", BindingFlags.NonPublic)!;
        ((IList)input.ItemsSource).Add(Activator.CreateInstance(rowType, sample));
        input.SelectedIndex = input.Items.Count - 1;
        await ClickAndWaitAsync(window, "BuildCarrier_Click");
        var tasks = Tasks(window);
        Require(tasks[0].State == WorkState.Completed, "Carrier build failed: " + tasks[0].Error);
        using (var archive = ZipFile.OpenRead(tasks[0].Outputs.First(path => path.EndsWith(".ipa"))))
        {
            Require(!archive.Entries.Any(entry => entry.FullName.Contains("/Watch/")), "Watch was retained");
            Require(archive.Entries.Count == archive.Entries.Select(entry => entry.FullName).Distinct().Count(), "Duplicate ZIP entries");
        }
        Invoke(window, "BuildCarrier_Click");
        Invoke(window, "CancelTask_Click");
        await WaitIdleAsync(window);
        Require(tasks[0].State == WorkState.Cancelled, "Cancellation did not persist");
        await ClickAndWaitAsync(window, "RetryTask_Click");
        Require(tasks[0].State == WorkState.Completed, "Retry failed: " + tasks[0].Error);
        await ClickAndWaitAsync(window, "ValidateIpa_Click");
        Require(tasks[0].State == WorkState.Failed, "Encrypted input was incorrectly accepted as clear");
        Require(((DataGrid)window.FindName("ValidationResults")).Items.Count > 0, "No architecture rows displayed");
        await ClickAndWaitAsync(window, "DiscoverTools_Click");
        Require(tasks[0].State == WorkState.Completed, "Debugger discovery failed");
        var tabs = (TabControl)window.FindName("WorkTabs");
        for (var index = 0; index < tabs.Items.Count; index++)
        {
            tabs.SelectedIndex = index;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            image.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(output, $"page-{index + 1}.png"));
            encoder.Save(file);
        }
        var count = tasks.Count;
        window.Close();
        var restored = new MainWindow();
        Require(Tasks(restored).Count == count, "Task history not restored");
        Require(((ListBox)restored.FindName("IpaList")).Items.Count > 0, "IPA library not restored");
        restored.Close();
    }

    private static IList<WorkTask> Tasks(MainWindow window) =>
        (IList<WorkTask>)((ListBox)window.FindName("HistoryList")).ItemsSource;

    private static async Task ClickAndWaitAsync(MainWindow window, string method)
    {
        Invoke(window, method);
        await WaitIdleAsync(window);
    }

    private static void Invoke(MainWindow window, string method) => typeof(MainWindow)
        .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [window, new RoutedEventArgs()]);

    private static async Task WaitIdleAsync(MainWindow window)
    {
        var cancel = (Button)window.FindName("CancelButton");
        var started = DateTime.UtcNow;
        while (cancel.IsEnabled)
        {
            if (DateTime.UtcNow - started > TimeSpan.FromMinutes(3))
                throw new TimeoutException("UI operation did not finish");
            await Task.Delay(50);
        }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
