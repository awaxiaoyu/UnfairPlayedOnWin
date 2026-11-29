using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace UnfairPlayedOnWin.App;

internal sealed record DeviceInfo(string Udid, string ConnectionType, bool IsUsb);

internal sealed record InstalledAppInfo(string BundleId, string DisplayName);

internal sealed record DeviceAgentHealth(
    int ProtocolVersion,
    string Pymobiledevice3Version,
    string PythonVersion,
    bool AppleMobileDeviceServicePresent);

internal sealed record DeviceCommandResult(int ExitCode, string Output, long? SizeBytes = null);

internal sealed class DeviceAgentException(string message) : Exception(message);

internal sealed class DeviceAgentClient : IAsyncDisposable
{
    private const int ProtocolVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly string _pythonPath;
    private readonly string _scriptPath;
    private Process? _process;
    private StreamWriter? _writer;
    private StreamReader? _reader;
    private string? _lastDiagnostic;
    public Action<string>? Log { get; set; }

    public DeviceAgentClient(string? pythonPath = null)
    {
        _pythonPath = pythonPath ?? Environment.GetEnvironmentVariable("UNFAIRPLAYED_DEVICE_AGENT_PYTHON")
            ?? @"D:\pymobiledevice3\agent\Scripts\python.exe";
        _scriptPath = Path.Combine(AppContext.BaseDirectory, "device-agent", "agent.py");
    }

    public async Task<DeviceAgentHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        var result = await SendAsync<DeviceAgentHealth>("health", new { }, cancellationToken);
        if (result.ProtocolVersion != ProtocolVersion)
        {
            throw new DeviceAgentException(
                $"Device Agent protocol mismatch: app expects {ProtocolVersion}, agent reports {result.ProtocolVersion}.");
        }

        return result;
    }

    public Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken cancellationToken = default) =>
        SendAsync<IReadOnlyList<DeviceInfo>>("device.list", new { }, cancellationToken);

    public Task<IReadOnlyList<InstalledAppInfo>> ListAppsAsync(string udid, bool includeSystem = false, CancellationToken cancellationToken = default) =>
        SendAsync<IReadOnlyList<InstalledAppInfo>>("app.list", new { udid, includeSystem }, cancellationToken);

    public Task<IReadOnlyList<string>> ListExportFilesAsync(string udid, string bundleId, CancellationToken cancellationToken = default) =>
        SendAsync<IReadOnlyList<string>>("container.list", new { udid, bundleId, relativePath = "Documents/Decrypted" }, cancellationToken);

    public Task<DeviceCommandResult> InstallAsync(
        string udid,
        string ipaPath,
        CancellationToken cancellationToken = default) =>
        SendAsync<DeviceCommandResult>("app.install", new { udid, ipa = ipaPath }, cancellationToken);

    public Task<DeviceCommandResult> LaunchAsync(
        string udid,
        string bundleId,
        IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken = default) =>
        SendAsync<DeviceCommandResult>("app.launch", new { udid, bundleId, environment }, cancellationToken);

    public Task<DeviceCommandResult> PullDocumentAsync(
        string udid,
        string bundleId,
        string relativePath,
        string destination,
        CancellationToken cancellationToken = default) =>
        SendAsync<DeviceCommandResult>(
            "container.pull",
            new { udid, bundleId, relativePath, destination },
            cancellationToken);

    public Task<DeviceCommandResult> PushDocumentAsync(
        string udid,
        string bundleId,
        string relativePath,
        string localFile,
        CancellationToken cancellationToken = default) =>
        SendAsync<DeviceCommandResult>(
            "container.push",
            new { udid, bundleId, relativePath, localFile },
            cancellationToken);

    private async Task<T> SendAsync<T>(
        string method,
        object parameters,
        CancellationToken cancellationToken)
    {
        await _requestLock.WaitAsync(cancellationToken);
        try
        {
            EnsureStarted();
            var id = Guid.NewGuid().ToString("N");
            var request = JsonSerializer.Serialize(new { id, method, @params = parameters }, JsonOptions);
            await _writer!.WriteLineAsync(request.AsMemory(), cancellationToken);
            await _writer.FlushAsync(cancellationToken);

            string? line;
            while (true)
            {
                line = await _reader!.ReadLineAsync(cancellationToken);
                if (line is null)
                    break;
                using var message = JsonDocument.Parse(line);
                if (!message.RootElement.TryGetProperty("event", out var eventName) || eventName.GetString() != "log")
                    break;
                Log?.Invoke(message.RootElement.GetProperty("message").GetString() ?? "");
            }
            if (line is null)
            {
                var diagnostic = string.IsNullOrWhiteSpace(_lastDiagnostic)
                    ? "Device Agent closed its output stream."
                    : _lastDiagnostic;
                await DisposeProcessAsync();
                throw new DeviceAgentException(diagnostic);
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("id", out var responseId) ||
                !string.Equals(responseId.GetString(), id, StringComparison.Ordinal))
            {
                throw new DeviceAgentException("Device Agent returned an unmatched response ID.");
            }

            if (!root.TryGetProperty("ok", out var success) || !success.GetBoolean())
            {
                var message = root.TryGetProperty("error", out var error) &&
                              error.TryGetProperty("message", out var text)
                    ? text.GetString()
                    : "Device operation failed.";
                throw new DeviceAgentException(message ?? "Device operation failed.");
            }

            if (!root.TryGetProperty("result", out var result))
            {
                throw new DeviceAgentException("Device Agent response is missing its result.");
            }

            return result.Deserialize<T>(JsonOptions)
                   ?? throw new DeviceAgentException("Device Agent returned an empty result.");
        }
        catch (OperationCanceledException)
        {
            await DisposeProcessAsync();
            throw;
        }
        catch (JsonException exception)
        {
            await DisposeProcessAsync();
            throw new DeviceAgentException($"Invalid Device Agent response: {exception.Message}");
        }
        finally
        {
            _requestLock.Release();
        }
    }

    private void EnsureStarted()
    {
        if (_process is { HasExited: false })
        {
            return;
        }

        if (!File.Exists(_pythonPath))
        {
            throw new DeviceAgentException(
                $"Python for the device adapter was not found: {_pythonPath}. See device-agent/README.md.");
        }

        if (!File.Exists(_scriptPath))
        {
            throw new DeviceAgentException($"Device Agent script was not found: {_scriptPath}.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = _pythonPath,
            WorkingDirectory = Path.GetDirectoryName(_scriptPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };
        startInfo.ArgumentList.Add("-u");
        startInfo.ArgumentList.Add(_scriptPath);
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";

        _process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        _lastDiagnostic = null;
        _process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
            {
                _lastDiagnostic = args.Data;
                Log?.Invoke(args.Data);
            }
        };

        if (!_process.Start())
        {
            throw new DeviceAgentException("Unable to start the Device Agent process.");
        }

        _writer = _process.StandardInput;
        _reader = _process.StandardOutput;
        _process.BeginErrorReadLine();
    }

    private async Task DisposeProcessAsync()
    {
        if (_process is null)
        {
            return;
        }

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
            }
        }
        catch (InvalidOperationException)
        {
            // The process exited between the state check and WaitForExitAsync.
        }
        finally
        {
            _process.Dispose();
            _process = null;
            _writer = null;
            _reader = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _requestLock.WaitAsync();
        try
        {
            if (_writer is not null)
            {
                _writer.Close();
            }

            if (_process is not null)
            {
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
                await DisposeProcessAsync();
            }
        }
        catch (TimeoutException)
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
            }

            await DisposeProcessAsync();
        }
        finally
        {
            _requestLock.Release();
            _requestLock.Dispose();
        }
    }
}
