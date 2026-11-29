using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UnfairPlayedOnWin.Core;

public enum WorkState { Pending, Running, Completed, Failed, Cancelled, Interrupted }

public sealed record FileCheckpoint(string Path, string Sha256);
public sealed record StageCheckpoint(string Name, List<FileCheckpoint> Files);

public sealed class WorkTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public WorkState State { get; set; }
    public string Stage { get; set; } = "等待执行";
    public string? Error { get; set; }
    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset Updated { get; set; } = DateTimeOffset.UtcNow;
    public int Attempt { get; set; }
    public Dictionary<string, string> Parameters { get; set; } = [];
    public List<FileCheckpoint> Inputs { get; set; } = [];
    public List<StageCheckpoint> Checkpoints { get; set; } = [];
    public List<string> Outputs { get; set; } = [];
    [JsonIgnore] public string Display => $"{Created.ToLocalTime():MM-dd HH:mm} · {Title} · {State} · {Stage}";
}

public sealed class TaskStore(string root)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly object _sync = new();
    public string Root { get; } = Path.GetFullPath(root);
    public event Action<WorkTask, string>? Logged;

    public string Folder(WorkTask task)
    {
        if (!Guid.TryParseExact(task.Id, "N", out _))
            throw new InvalidDataException("任务 ID 无效。");
        return Path.Combine(Root, task.Id);
    }

    public string Output(WorkTask task, string name)
    {
        if (name != Path.GetFileName(name))
            throw new ArgumentException("输出必须为文件名。", nameof(name));
        var folder = Path.Combine(Folder(task), "output");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, name);
    }

    public IReadOnlyList<WorkTask> Load()
    {
        Directory.CreateDirectory(Root);
        var tasks = new List<WorkTask>();
        foreach (var path in Directory.EnumerateFiles(Root, "task.json", SearchOption.AllDirectories))
        {
            try
            {
                var task = JsonSerializer.Deserialize<WorkTask>(File.ReadAllText(path), JsonOptions);
                if (task is null || !string.Equals(Path.GetDirectoryName(path), Folder(task), StringComparison.OrdinalIgnoreCase))
                    continue;
                if (task.State is WorkState.Running or WorkState.Pending)
                {
                    task.State = WorkState.Interrupted;
                    task.Error = "上次进程结束，点击恢复以检查已有产物并从未完成阶段继续。";
                    Save(task);
                }
                tasks.Add(task);
            }
            catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
            {
                File.AppendAllText(Path.Combine(Root, "recovery-errors.log"), $"{path}: {exception.Message}\n");
            }
        }
        return tasks.OrderByDescending(task => task.Created).ToArray();
    }

    public WorkTask Create(string kind, string title, Dictionary<string, string> parameters)
    {
        var task = new WorkTask { Kind = kind, Title = title, Parameters = parameters };
        Save(task);
        Log(task, "已创建任务。");
        return task;
    }

    public void Save(WorkTask task)
    {
        lock (_sync)
        {
            Directory.CreateDirectory(Folder(task));
            task.Updated = DateTimeOffset.UtcNow;
            var path = Path.Combine(Folder(task), "task.json");
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(task, JsonOptions), new UTF8Encoding(false));
            File.Move(path + ".tmp", path, overwrite: true);
        }
    }

    public void Log(WorkTask task, string message)
    {
        var line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] {message}";
        lock (_sync)
        {
            File.AppendAllText(Path.Combine(Folder(task), "task.log"), line + Environment.NewLine, new UTF8Encoding(false));
        }
        Logged?.Invoke(task, line);
    }

    public async Task BeginAsync(WorkTask task, IEnumerable<string> inputs, CancellationToken cancellationToken)
    {
        var fingerprints = new List<FileCheckpoint>();
        foreach (var path in inputs.Distinct(StringComparer.OrdinalIgnoreCase))
            fingerprints.Add(await FingerprintAsync(path, cancellationToken));
        if (!task.Inputs.SequenceEqual(fingerprints))
        {
            if (task.Checkpoints.Count > 0)
                Log(task, "输入文件发生变化，已清除旧检查点。");
            task.Checkpoints.Clear();
            task.Inputs = fingerprints;
        }
        task.Attempt++;
        task.State = WorkState.Running;
        task.Stage = "执行中";
        task.Error = null;
        Save(task);
        Log(task, $"开始第 {task.Attempt} 次执行。");
    }

    public async Task StageAsync(WorkTask task, string name, IReadOnlyList<string> outputs,
        Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var checkpoint = task.Checkpoints.FirstOrDefault(stage => stage.Name == name);
        if (checkpoint is not null && outputs.Count > 0 && checkpoint.Files.Count == outputs.Count)
        {
            var valid = true;
            for (var index = 0; index < outputs.Count; index++)
            {
                if (!File.Exists(outputs[index]) || await FingerprintAsync(outputs[index], cancellationToken) != checkpoint.Files[index])
                {
                    valid = false;
                    break;
                }
            }
            if (valid)
            {
                Log(task, $"恢复：{name} 的输出 SHA-256 一致，跳过已完成阶段。");
                return;
            }
        }
        if (checkpoint is not null)
        {
            var index = task.Checkpoints.IndexOf(checkpoint);
            task.Checkpoints.RemoveRange(index, task.Checkpoints.Count - index);
        }
        task.Stage = name;
        Save(task);
        Log(task, "开始阶段：" + name);
        await action(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var files = new List<FileCheckpoint>();
        foreach (var path in outputs)
        {
            files.Add(await FingerprintAsync(path, cancellationToken));
            if (!task.Outputs.Contains(path, StringComparer.OrdinalIgnoreCase))
                task.Outputs.Add(path);
        }
        if (files.Count > 0)
            task.Checkpoints.Add(new StageCheckpoint(name, files));
        Save(task);
        Log(task, "完成阶段：" + name);
    }

    public void Finish(WorkTask task, WorkState state, string? error = null)
    {
        task.State = state;
        if (state == WorkState.Completed)
            task.Stage = "已完成";
        task.Error = error;
        Save(task);
        Log(task, error is null ? $"任务结束：{state}" : $"任务结束：{state} · {error}");
    }

    private static async Task<FileCheckpoint> FingerprintAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return new FileCheckpoint(Path.GetFullPath(path), Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)));
    }
}
