namespace UnfairPlayedOnWin.Core.Tests;

public sealed class TaskStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "unfairplayed-task-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RestartMarksRunningTaskInterruptedAndKeepsFullLog()
    {
        var store = new TaskStore(_root);
        var task = store.Create("validate", "验证", []);
        await store.BeginAsync(task, [], CancellationToken.None);
        store.Log(task, "streamed output 中文");
        var recovered = Assert.Single(new TaskStore(_root).Load());
        Assert.Equal(WorkState.Interrupted, recovered.State);
        Assert.Contains("streamed output 中文", File.ReadAllText(Path.Combine(store.Folder(task), "task.log")));
    }

    [Fact]
    public async Task ResumeSkipsOnlyVerifiedOutputAndRebuildsWhenChanged()
    {
        var store = new TaskStore(_root);
        var task = store.Create("carrier", "构建", []);
        await store.BeginAsync(task, [], CancellationToken.None);
        var output = store.Output(task, "output.ipa");
        var calls = 0;
        async Task Build(CancellationToken token)
        {
            calls++;
            await File.WriteAllTextAsync(output, "valid output", token);
        }
        await store.StageAsync(task, "build", [output], Build, CancellationToken.None);
        await store.StageAsync(task, "build", [output], Build, CancellationToken.None);
        Assert.Equal(1, calls);
        await File.WriteAllTextAsync(output, "tampered");
        await store.StageAsync(task, "build", [output], Build, CancellationToken.None);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task InputChangeInvalidatesCheckpointsAndCancellationDoesNotCommitStage()
    {
        var store = new TaskStore(_root);
        var task = store.Create("inject", "注入", []);
        var input = store.Output(task, "input.ipa");
        var output = store.Output(task, "output.ipa");
        await File.WriteAllTextAsync(input, "original");
        await store.BeginAsync(task, [input], CancellationToken.None);
        await store.StageAsync(task, "build", [output], token => File.WriteAllTextAsync(output, "result", token), CancellationToken.None);
        await File.WriteAllTextAsync(input, "different");
        await store.BeginAsync(task, [input], CancellationToken.None);
        Assert.Empty(task.Checkpoints);
        using var cancelled = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.StageAsync(task, "cancel", [output], token =>
        {
            cancelled.Cancel();
            return Task.CompletedTask;
        }, cancelled.Token));
        Assert.Empty(task.Checkpoints);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
