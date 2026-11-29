using System.Diagnostics;
using System.IO;
using System.Text;

namespace UnfairPlayedOnWin.App;

internal sealed class ToolRunner
{
    private Process? _process;
    public bool IsRunning => _process is { HasExited: false };

    public async Task<int> RunAsync(string python, string script, string request,
        Action<string> log, CancellationToken cancellationToken, string? exitCommands = null)
    {
        if (!File.Exists(python))
            throw new FileNotFoundException("请选择可用的 Python 3.12（调试页可修改路径）。", python);
        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetDirectoryName(script)!
        };
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.Environment["PYTHONUNBUFFERED"] = "1";
        start.Environment["NO_COLOR"] = "1";
        start.Environment["TERM"] = "dumb";
        start.ArgumentList.Add("-u");
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(request);
        using var process = new Process { StartInfo = start };
        process.Start();
        _process = process;
        var standardOutput = PumpAsync(process.StandardOutput);
        var standardError = PumpAsync(process.StandardError);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(standardOutput, standardError);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            if (exitCommands is not null && !process.HasExited)
            {
                try
                {
                    await process.StandardInput.WriteLineAsync(exitCommands);
                    await process.StandardInput.FlushAsync();
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                }
                catch (Exception exception) when (exception is IOException or InvalidOperationException or TimeoutException) { }
            }
            throw;
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(standardOutput, standardError);
            _process = null;
        }

        async Task PumpAsync(StreamReader reader)
        {
            var buffer = new char[2048];
            int count;
            while ((count = await reader.ReadAsync(buffer)) > 0)
                log(new string(buffer, 0, count));
        }
    }

    public async Task SendAsync(string command)
    {
        if (_process is not { HasExited: false })
            throw new InvalidOperationException("没有正在运行的调试器。");
        await _process.StandardInput.WriteLineAsync(command);
        await _process.StandardInput.FlushAsync();
    }
}
