using LanTransfer.Domain;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;
using LanTransfer.Testing;
using Xunit;
using static LanTransfer.Engine.Tests.XferKit;

namespace LanTransfer.Engine.Tests;

/// <summary>FileTransferEngine 的恢复、清理与放弃（任务 18.6、18.9，与 Kotlin 侧 FileTransferRecoveryTest 对应）。</summary>
public sealed class FileTransferRecoveryTests
{
    // ---- pending_cancel（18.9） ----

    [Fact]
    public async Task CancelInterrupted_LocalCancelledAndPendingCancelSaved_DeliveredWithin2sOfNextSession()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        w.AutoAccept();
        var id = await w.InterruptedTransferAsync(gate);
        w.A.Engine.Cancel(id);
        await w.A.AwaitStateAsync(id, TaskState.Cancelled);
        Assert.Equal([id], w.A.Db.PendingCancels().Select(p => p.TransferId).ToArray());
        Assert.Equal(TaskState.Interrupted, w.B.State(id));
        var t0 = w.Clock.MonotonicMs();
        Assert.IsType<OpenResult.Ok>(await Kit.Within(w.A.D.Manager.OpenAsync(new Target.Device(w.B.D.Id))));
        await w.B.AwaitStateAsync(id, TaskState.PeerCancelled);
        Assert.True(w.Clock.MonotonicMs() - t0 <= 2_000);
        await Kit.WaitUntilAsync(() => w.A.Db.PendingCancels().Count == 0, "pending_cancel 删除");
        await Kit.WaitUntilAsync(() => w.B.Storage.TempRefs.Count == 0, "删除临时文件");
    }

    [Fact]
    public async Task CancelInterrupted_WithExistingSession_DeliveredImmediately()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        w.AutoAccept();
        var id = await w.InterruptedTransferAsync(gate);
        Assert.IsType<OpenResult.Ok>(await Kit.Within(w.A.D.Manager.OpenAsync(new Target.Device(w.B.D.Id))));
        w.A.Engine.Cancel(id);
        await w.B.AwaitStateAsync(id, TaskState.PeerCancelled);
        await Kit.WaitUntilAsync(() => w.A.Db.PendingCancels().Count == 0, "pending_cancel 已送达");
    }

    // ---- E4：提交失败与接收目录 ----

    [Fact]
    public async Task CommitFails_FileWriteFailed_TaskInterrupted_TempKept_ResumeRevalidatesAndCommits()
    {
        using var w = new XferWorld();
        w.AutoAccept();
        w.B.Storage.CommitFailure = _ => "被占用";
        var r = w.A.File("doc.pdf", 300_000);
        var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [r]));
        await w.B.AwaitStateAsync(id, TaskState.Interrupted);
        await w.A.AwaitStateAsync(id, TaskState.Interrupted);
        Assert.Equal(new InterruptInfo(InterruptReason.WriteFailed, "被占用"), w.B.TaskOf(id).Interrupt);
        Assert.Equal(FileState.WriteFailed, w.B.TaskOf(id).Files[0].State);
        Assert.Equal(300_000L, w.B.Storage.Length(Assert.Single(w.B.Storage.TempRefs)));
        w.B.Storage.CommitFailure = _ => null;
        Assert.Equal(new ResumeResult.Started(), await Kit.Within(w.B.Engine.ResumeAsync(id)));
        await w.B.AwaitStateAsync(id, TaskState.Completed);
        await w.A.AwaitStateAsync(id, TaskState.Completed);
        Assert.Equal(w.A.Content(r), w.B.Received()["doc.pdf"]);
    }

    [Fact]
    public async Task ReceiveDirFixedAtAccept_LaterSettingChangeDoesNotAffectTask()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        w.AutoAccept();
        var id = await w.InterruptedTransferAsync(gate);
        var other = new DirRef.Path("/other");
        w.B.Settings.Update(_ => new Settings(other));
        gate.Release();
        Assert.Equal(new ResumeResult.Started(), await Kit.Within(w.A.Engine.ResumeAsync(id)));
        await w.B.AwaitStateAsync(id, TaskState.Completed);
        Assert.Equal(["big"], w.B.Received().Keys.ToArray());
        Assert.Empty(w.B.Storage.FilesIn(other));
        Assert.Equal(DirRef.Default.Instance, w.B.TaskOf(id).ReceiveDir);
    }

    // ---- 启动恢复与临时文件清理（17.7、17.9、M3.2） ----

    [Fact]
    public async Task Restore_RunningResumingToAppKilled_OfferingAwaitingToConnectionLost_InterruptedKeepsReason_TerminalUnchanged()
    {
        using var w = new XferWorld();
        TransferTask Make(TransferId id, TaskState state, Direction dir = Direction.Send, InterruptInfo? interrupt = null) => new(
            id, w.B.D.Id, "B", dir, state, interrupt, dir == Direction.Receive ? DirRef.Default.Instance : null, new RecordTime(1, 480), 1,
            new ValueList<TransferFile>([new TransferFile(id, 0, 0, "f", 10, "a/b", null, FileState.Waiting)]));
        var ids = Enumerable.Range(1, 6).Select(Tid).ToArray();
        w.A.Store.Save(Make(ids[0], TaskState.Running));
        w.A.Store.Save(Make(ids[1], TaskState.Resuming, Direction.Receive));
        w.A.Store.Save(Make(ids[2], TaskState.Offering));
        w.A.Store.Save(Make(ids[3], TaskState.AwaitingUser, Direction.Receive));
        w.A.Store.Save(Make(ids[4], TaskState.Interrupted, interrupt: new InterruptInfo(InterruptReason.PeerUnresponsive)));
        w.A.Store.Save(Make(ids[5], TaskState.Cancelled));
        await w.A.Engine.RestoreOnStartupAsync();
        Assert.Equal(new InterruptInfo(InterruptReason.AppKilled), w.A.Store.Get(ids[0])!.Interrupt);
        Assert.Equal(TaskState.Interrupted, w.A.Store.Get(ids[1])!.State);
        Assert.Equal(TaskState.ConnectionLost, w.A.Store.Get(ids[2])!.State);
        Assert.Equal(TaskState.ConnectionLost, w.A.Store.Get(ids[3])!.State);
        Assert.Equal(new InterruptInfo(InterruptReason.PeerUnresponsive), w.A.Store.Get(ids[4])!.Interrupt);
        Assert.Equal(TaskState.Cancelled, w.A.Store.Get(ids[5])!.State);
        Assert.Equal(3, w.A.Engine.UnfinishedCount.Value);
        Assert.Null(w.A.State(ids[5])); // 已结束的任务不载入
    }

    [Fact]
    public async Task TempFileJanitor_DeletesOver24hNotActive_Exactly24hKept_RunsHourlyAfterStartup()
    {
        using var w = new XferWorld();
        var s = w.A.Storage;
        var now = w.Clock.WallMs();
        var old = s.CreateTemp(DirRef.Default.Instance, Tid(1), 0);
        var edge = s.CreateTemp(DirRef.Default.Instance, Tid(2), 0);
        var fresh = s.CreateTemp(DirRef.Default.Instance, Tid(3), 0);
        s.Temp(old)!.LastWriteUtcMs = now - TempFileSelector.MaxAgeMs - 1;
        s.Temp(edge)!.LastWriteUtcMs = now - TempFileSelector.MaxAgeMs;
        s.Temp(fresh)!.LastWriteUtcMs = now - (23 * 3_600_000L);
        await w.A.Engine.RestoreOnStartupAsync();
        Assert.Equal([edge, fresh], s.TempRefs);

        // 没有连接，可以一步推进
        w.Clock.AdvanceBy(3_600_000L - 1);
        await Kit.Settle();
        Assert.Equal([edge, fresh], s.TempRefs);
        w.Clock.AdvanceBy(1);
        await Kit.WaitUntilAsync(() => s.TempRefs.SequenceEqual([fresh]), "第 1 小时的清理");
        w.Clock.AdvanceBy(3_600_000L);
        await Kit.WaitUntilAsync(() => s.TempRefs.Count == 0, "第 2 小时的清理");
    }

    [Fact]
    public async Task TempOfActiveTask_NotCleaned()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        w.AutoAccept();
        var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File("big", Big, gate: gate)]));
        await w.B.AwaitDataAsync(id);
        var temp = Assert.Single(w.B.Storage.TempRefs);
        w.B.Storage.Temp(temp)!.LastWriteUtcMs = 0;
        await w.B.Engine.RunJanitorAsync();
        Assert.Equal([temp], w.B.Storage.TempRefs);
    }

    [Fact]
    public async Task TxtCache_DeletedWhenSendEnds_StartupDeletesUnreferenced()
    {
        using var w = new XferWorld();
        w.AutoAccept();
        var r = Assert.IsType<WriteResult<SourceRef>.Ok>(w.A.Cache.Write("aa", "文字_1.txt", [1, 2, 3])).Value;
        var stale = Assert.IsType<WriteResult<SourceRef>.Ok>(w.A.Cache.Write("bb", "文字_2.txt", [4])).Value;
        var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [r]));
        await w.A.AwaitStateAsync(id, TaskState.Completed);
        Assert.False(w.A.Cache.Owns(r));
        Assert.True(w.A.Cache.Owns(stale));
        await w.A.Engine.RestoreOnStartupAsync();
        Assert.Empty(w.A.Cache.List());
    }

    // ---- 放弃与解除配对（20.5、20.10、Q7） ----

    [Fact]
    public async Task AbandonAll_AwaitingRejected_RunningCancelled_TasksEmpty_UnfinishedZero()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        var waiting = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File("x", 10)]));
        await w.B.AwaitStateAsync(waiting, TaskState.AwaitingUser);
        w.B.D.Trust.SetAutoAccept(w.A.D.Id, true);
        var running = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File("big", Big, gate: gate)]));
        await w.B.AwaitDataAsync(running);
        Assert.Equal(2, w.B.Engine.UnfinishedCount.Value);
        await w.B.Engine.AbandonAllAsync();
        Assert.Empty(w.B.Engine.Tasks.Value);
        Assert.Equal(0, w.B.Engine.UnfinishedCount.Value);
        Assert.Equal(TaskState.Rejected, w.B.Store.Get(waiting)!.State);
        Assert.Equal(TaskState.Cancelled, w.B.Store.Get(running)!.State);
        await w.A.AwaitStateAsync(waiting, TaskState.Rejected);
        await w.A.AwaitStateAsync(running, TaskState.PeerCancelled);
        await Kit.WaitUntilAsync(() => w.B.Storage.TempRefs.Count == 0, "删除临时文件");
    }

    [Fact]
    public async Task AbandonInterrupted_CancelledAndPendingCancelSaved()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        w.AutoAccept();
        var id = await w.InterruptedTransferAsync(gate);
        await w.B.Engine.AbandonAsync(id);
        Assert.Equal(TaskState.Cancelled, w.B.State(id));
        Assert.Equal([id], w.B.Db.PendingCancels().Select(p => p.TransferId).ToArray());
    }

    [Fact]
    public async Task CancelPeer_AllUnfinishedCancelledLocally_PeerGetsUnpairedCancel()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        w.AutoAccept();
        var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File("big", Big, gate: gate)]));
        await w.B.AwaitDataAsync(id);
        await w.A.Engine.CancelPeerAsync(w.B.D.Id);
        Assert.Equal(TaskState.Cancelled, w.A.State(id));
        await w.B.AwaitStateAsync(id, TaskState.PeerCancelled);
        Assert.Equal(TaskState.Cancelled, w.A.Store.Get(id)!.State);
    }

    [Fact]
    public async Task ForgetPeer_CancelsUnfinished_And_RemovesAllPeerTasksIncludingFinished()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        w.AutoAccept();
        var done = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File("small", 10)]));
        await w.A.AwaitStateAsync(done, TaskState.Completed);
        var running = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File("big", Big, gate: gate)]));
        await w.B.AwaitDataAsync(running);
        await w.A.Engine.ForgetPeerAsync(w.B.D.Id);
        Assert.Empty(w.A.Engine.Tasks.Value);
        Assert.Equal(0, w.A.Engine.UnfinishedCount.Value);
        Assert.Equal(TaskState.Cancelled, w.A.Store.Get(running)!.State);
        await w.B.AwaitStateAsync(running, TaskState.PeerCancelled);
    }

    [Fact]
    public async Task SettledView_MatchesEngineSnapshotOfFinishedTask()
    {
        using var w = new XferWorld();
        w.AutoAccept();
        var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File("small", 10), w.A.File("empty", 0)]));
        await w.A.AwaitStateAsync(id, TaskState.Completed);
        var live = w.A.Engine.Tasks.Value.First(t => t.Id == id);
        Assert.Equal(live, TransferTaskView.Settled(live.Task));
    }

    // ---- 续传计时与前缀哈希（T1、17.10） ----

    private static Task WithinAsync(Task task, int timeoutMs = 10_000) => task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), Kit.Ct);

    [Fact]
    public async Task Resume_ReceiverPrefixHashLongerThan10s_StillCompletes()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        using var hold = new ManualResetEventSlim(false);
        w.AutoAccept();
        var id = await w.InterruptedTransferAsync(gate);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // B 续传时读取临时文件（长度、哈希）停住，模拟很慢的磁盘
        w.B.Hooks.BeforeTempRead = _ =>
        {
            entered.TrySetResult();
            hold.Wait(TimeSpan.FromSeconds(30));
        };
        gate.Release();
        var t0 = w.Clock.MonotonicMs();
        Assert.Equal(new ResumeResult.Started(), await Kit.Within(w.A.Engine.ResumeAsync(id)));
        await WithinAsync(entered.Task);
        await TextKit.StepToAsync(w.Clock, t0 + 12_000);
        await Kit.Settle();
        Assert.Equal(TaskState.Resuming, w.B.State(id));
        Assert.True(w.B.View(id)!.CheckingPrefix);
        Assert.Equal(TaskState.Resuming, w.A.State(id));
        w.B.Hooks.BeforeTempRead = null;
        hold.Set();
        await w.A.AwaitStateAsync(id, TaskState.Completed);
        await w.B.AwaitStateAsync(id, TaskState.Completed);
        Assert.Equal(w.A.Content(new SourceRef("src:A/big")), w.B.Received()["big"]);
    }

    [Fact]
    public async Task Resume_TempLengthUnchanged_ReusesWriterDigest_NoTempReread()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        w.AutoAccept();
        var id = await w.InterruptedTransferAsync(gate);
        await Kit.Settle();
        var reads = w.B.Hooks.OpenReads;
        gate.Release();
        Assert.Equal(new ResumeResult.Started(), await Kit.Within(w.A.Engine.ResumeAsync(id)));
        await w.A.AwaitStateAsync(id, TaskState.Completed);
        await w.B.AwaitStateAsync(id, TaskState.Completed);
        Assert.Equal(reads, w.B.Hooks.OpenReads);
        Assert.Equal(w.A.Content(new SourceRef("src:A/big")), w.B.Received()["big"]);
    }

    [Fact]
    public async Task Resume_PeerNeverSendsResumeState_BackToInterruptedAfterStepTimeout()
    {
        using var w = new XferWorld(new TransferTimings { ResumeStepMs = 5_000, PrefixHashBytesPerSec = long.MaxValue });
        using var gate = new ReadGate();
        w.AutoAccept();
        var id = await w.InterruptedTransferAsync(gate);
        var never = new TaskCompletionSource();
        w.B.BeforeDispatch = m => m is ResumeRequest ? never.Task : Task.CompletedTask;
        gate.Release();
        var t0 = w.Clock.MonotonicMs();
        Assert.Equal(new ResumeResult.Started(), await Kit.Within(w.A.Engine.ResumeAsync(id)));
        await TextKit.StepToAsync(w.Clock, t0 + 4_999, step: 100);
        await Kit.Settle();
        Assert.Equal(TaskState.Resuming, w.A.State(id));
        await TextKit.StepToAsync(w.Clock, t0 + 5_100, step: 100);
        await w.A.AwaitStateAsync(id, TaskState.Interrupted);
        Assert.Single(w.B.Storage.TempRefs);
        never.TrySetResult();
    }

    // ---- 写盘任务异常（T2） ----

    [Fact]
    public async Task StoragePortThrows_FileWriteFailed_BothInterrupted_ResumeCompletes()
    {
        using var w = new XferWorld();
        w.AutoAccept();
        w.B.Hooks.CreateTempError = _ => new IOException("磁盘不可用");
        var r = w.A.File("doc", 300_000);
        var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [r]));
        await w.B.AwaitStateAsync(id, TaskState.Interrupted);
        await w.A.AwaitStateAsync(id, TaskState.Interrupted);
        Assert.Equal(FileState.WriteFailed, w.B.TaskOf(id).Files[0].State);
        Assert.Equal(new InterruptInfo(InterruptReason.WriteFailed, "磁盘不可用"), w.B.TaskOf(id).Interrupt);
        w.B.Hooks.CreateTempError = null;
        Assert.Equal(new ResumeResult.Started(), await Kit.Within(w.A.Engine.ResumeAsync(id)));
        await w.A.AwaitStateAsync(id, TaskState.Completed);
        await w.B.AwaitStateAsync(id, TaskState.Completed);
        Assert.Equal(w.A.Content(r), w.B.Received()["doc"]);
    }

    // ---- 迟到的提交结果（T5） ----

    [Fact]
    public async Task CancelDuringCommit_TaskCancelled_SavedFileRecordedCompletedAndKept()
    {
        using var w = new XferWorld();
        w.AutoAccept();
        w.B.Hooks.BeforeCommit = _ =>
        {
            foreach (var v in w.B.Engine.Tasks.Value)
            {
                w.B.Engine.Cancel(v.Id);
            }
        };
        var r = w.A.File("doc", 300_000);
        var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [r]));
        await w.B.AwaitStateAsync(id, TaskState.Cancelled);
        await w.B.AwaitAsync(l => l.Any(v => v.Id == id && v.Task.Files[0].State == FileState.Completed));
        Assert.Equal("doc", w.B.TaskOf(id).Files[0].FinalName);
        await Kit.WaitUntilAsync(() => w.B.Store.Get(id)?.Files[0].State == FileState.Completed, "记录已完成");
        await w.A.AwaitStateAsync(id, TaskState.PeerCancelled);
        await Kit.Settle(200);
        Assert.Equal(w.A.Content(r), w.B.Received()["doc"]);
    }

    [Fact]
    public async Task ResumeWhileOldWriterStillCommitting_WaitsForIt_FileNotReceivedTwice()
    {
        using var w = new XferWorld();
        using var hold = new ManualResetEventSlim(false);
        w.AutoAccept();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        w.B.Hooks.BeforeCommit = _ =>
        {
            entered.TrySetResult();
            hold.Wait(TimeSpan.FromSeconds(30));
        };
        var r = w.A.File("doc", 300_000);
        var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [r]));
        await WithinAsync(entered.Task);
        w.B.Hooks.BeforeCommit = null;
        w.Cut();
        await w.B.AwaitStateAsync(id, TaskState.Interrupted);
        await w.A.AwaitStateAsync(id, TaskState.Interrupted);
        Assert.Equal(new ResumeResult.Started(), await Kit.Within(w.A.Engine.ResumeAsync(id)));
        await w.B.AwaitStateAsync(id, TaskState.Resuming);
        hold.Set();
        await w.A.AwaitStateAsync(id, TaskState.Completed);
        await w.B.AwaitStateAsync(id, TaskState.Completed);
        Assert.Equal(["doc"], w.B.Received().Keys.ToArray());
        Assert.Equal(w.A.Content(r), w.B.Received()["doc"]);
    }

    // ---- 内存中的已结束任务（T6） ----

    [Fact]
    public async Task SettledTasks_OnlyNewestSettledKeptInMemory_UnfinishedAllKept_ViewsReused()
    {
        using var w = new XferWorld(new TransferTimings { SettledKept = 3 });
        var waiting = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File("w", 10)]));
        await w.B.AwaitStateAsync(waiting, TaskState.AwaitingUser);
        w.AutoAccept();
        var done = new List<TransferId>();
        for (var i = 1; i <= 5; i++)
        {
            var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File($"f{i}", 10)]));
            await w.A.AwaitStateAsync(id, TaskState.Completed);
            await w.B.AwaitStateAsync(id, TaskState.Completed);
            done.Add(id);
        }

        TransferId[] expected = [waiting, .. done.TakeLast(3)];
        await Kit.WaitUntilAsync(() => w.A.Engine.Tasks.Value.Select(v => v.Id).SequenceEqual(expected), "A 只保留最近 3 个");
        await Kit.WaitUntilAsync(() => w.B.Engine.Tasks.Value.Select(v => v.Id).SequenceEqual(expected), "B 只保留最近 3 个");
        foreach (var id in done)
        {
            Assert.Equal(TaskState.Completed, w.B.Store.Get(id)?.State);
        }

        var kept = w.A.Engine.Tasks.Value.First(v => v.Id == done[^1]);
        w.B.Engine.Reject(waiting);
        await w.A.AwaitStateAsync(waiting, TaskState.Rejected);
        TransferId[] after = [waiting, .. done.TakeLast(2)];
        await Kit.WaitUntilAsync(() => w.A.Engine.Tasks.Value.Select(v => v.Id).SequenceEqual(after), "A 移出最早结束的任务");
        Assert.Same(kept, w.A.Engine.Tasks.Value.First(v => v.Id == done[^1]));
    }

    // ---- 续传与命令的等待方总会得到结果（T7、T8） ----

    [Fact]
    public async Task CancelDuringResumeConnect_ResumeReturnsNotResumableImmediately()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        w.AutoAccept();
        var id = await w.InterruptedTransferAsync(gate);
        gate.Release();
        w.A.D.Transport.ConnectBehavior = _ => new ConnectBehavior.Hang();
        var r = w.A.Engine.ResumeAsync(id);
        await w.A.AwaitStateAsync(id, TaskState.Resuming);
        w.A.Engine.Cancel(id);
        Assert.Equal(new ResumeResult.NotResumable(), await Kit.Within(r));
        await w.A.AwaitStateAsync(id, TaskState.Cancelled);
    }

    [Fact]
    public async Task ResumeConnectPhase10s_ReturnsConnectFailed_TaskStaysInterrupted()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        w.AutoAccept();
        var id = await w.InterruptedTransferAsync(gate);
        gate.Release();
        w.A.D.Transport.ConnectBehavior = _ => new ConnectBehavior.Hang();
        var t0 = w.Clock.MonotonicMs();
        var r = w.A.Engine.ResumeAsync(id);
        await w.A.AwaitStateAsync(id, TaskState.Resuming);
        await TextKit.StepToAsync(w.Clock, t0 + 10_000);
        Assert.IsType<ResumeResult.ConnectFailed>(await Kit.Within(r));
        await w.A.AwaitStateAsync(id, TaskState.Interrupted);
    }

    [Fact]
    public async Task PortThrowsWhileHandlingCommand_CallersStillComplete_EngineKeepsWorking()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        w.AutoAccept();
        w.A.Faults.UnfinishedError = new IOException("数据库不可读");
        await WithinAsync(w.A.Engine.RestoreOnStartupAsync());
        w.A.Faults.UnfinishedError = null;
        var ids = new List<TransferId>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add(await w.InterruptedTransferAsync(gate));
        }

        w.A.Faults.PendingCancelError = new InvalidOperationException("pending_cancel 写入异常");
        await WithinAsync(w.A.Engine.AbandonAsync(ids[0]));
        await WithinAsync(w.A.Engine.CancelPeerAsync(w.B.D.Id));
        await WithinAsync(w.A.Engine.ForgetPeerAsync(w.B.D.Id));
        w.A.Faults.PendingCancelError = null;
        await WithinAsync(w.A.Engine.AbandonAllAsync());
        Assert.Empty(w.A.Engine.Tasks.Value);
        gate.Release();
        var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File("after", 1_000)]));
        await w.A.AwaitStateAsync(id, TaskState.Completed);
    }

    // ---- Session 关闭与它之前收到的消息（S3） ----

    [Fact]
    public async Task SessionClosedWhileLastFileResultStillQueued_ClosureAppliedAfterIt_TaskCompleted()
    {
        using var w = new XferWorld();
        w.AutoAccept();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        w.A.BeforeDispatch = m =>
        {
            if (m is not FileResult)
            {
                return Task.CompletedTask;
            }

            held.TrySetResult();
            return release.Task;
        };
        var r = w.A.File("doc", 100_000);
        var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [r]));
        await WithinAsync(held.Task);
        w.Cut();
        await Kit.WaitUntilAsync(() => w.A.D.Manager.GetSession(w.B.D.Id) is null, "A 的 Session 已关闭");
        await Kit.Settle(100);
        Assert.Equal(TaskState.Running, w.A.State(id));
        release.TrySetResult();
        await w.A.AwaitStateAsync(id, TaskState.Completed);
        await Kit.Settle(100);
        Assert.Equal(TaskState.Completed, w.A.State(id));
    }

    [Fact]
    public async Task FileOfferDispatchedAfterSessionClosed_CreatesNoTask()
    {
        using var w = new XferWorld();
        var raw = new TestDevice("R", 5, Kit.Iface("wlan0", 192, 168, 1, 9), w.Net, w.Clock);
        raw.Trusts(w.B.D);
        w.B.D.Trusts(raw);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        w.B.BeforeDispatch = m =>
        {
            if (m is not FileOffer)
            {
                return Task.CompletedTask;
            }

            held.TrySetResult();
            return release.Task;
        };
        var s = Assert.IsType<OpenResult.Ok>(await Kit.Within(raw.Manager.OpenAsync(new Target.Device(w.B.D.Id)))).Session;
        var tid = Tid(8);
        s.Send(new FileOffer(tid, new ValueList<FileEntry>([new FileEntry("x", 10, "a/b")])));
        await WithinAsync(held.Task);
        w.Cut();
        await Kit.WaitUntilAsync(() => w.B.D.Manager.GetSession(raw.Id) is null, "B 的 Session 已关闭");
        release.TrySetResult();
        await Kit.Settle(200);
        Assert.Null(w.B.View(tid));
        Assert.Null(w.B.Store.Get(tid));
    }

    // ---- 删除会话的引擎部分（D8） ----

    [Fact]
    public async Task ForgetPeer_DeletesTempsAndCancelsNotificationsOfRemovedTasks_KeepsReceivedFiles()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        w.AutoAccept();
        w.B.Lifecycle.SetBackground(true);
        var done = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File("small", 10)]));
        await w.B.AwaitStateAsync(done, TaskState.Completed);
        var id = await w.InterruptedTransferAsync(gate);
        await Kit.WaitUntilAsync(() => w.B.Notifier.Active.Any(kv => kv.Key == new NotifyKey.Transfer(id)), "中断通知");
        Assert.Contains(w.B.Notifier.Active, kv => kv.Key == new NotifyKey.File(done, 0));
        await WithinAsync(w.B.Engine.ForgetPeerAsync(w.A.D.Id));
        Assert.Empty(w.B.Engine.Tasks.Value);
        await Kit.WaitUntilAsync(() => w.B.Storage.TempRefs.Count == 0, "删除临时文件");
        Assert.DoesNotContain(
            w.B.Notifier.Active,
            kv => kv.Key == new NotifyKey.Transfer(id) || kv.Key == new NotifyKey.File(done, 0) || kv.Key == new NotifyKey.Transfer(done));
        Assert.Contains("small", w.B.Received().Keys);
    }

    [Fact]
    public async Task R7_ForgetPeer_AlsoCancelsNotificationsOfTasksEvictedFromMemory()
    {
        using var w = new XferWorld(new TransferTimings { SettledKept = 1 });
        w.AutoAccept();
        w.B.Lifecycle.SetBackground(true);
        var done = new List<TransferId>();
        for (var i = 1; i <= 3; i++)
        {
            var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File($"f{i}", 10)]));
            await w.B.AwaitStateAsync(id, TaskState.Completed);
            done.Add(id);
        }

        await Kit.WaitUntilAsync(() => w.B.View(done[0]) is null, "最早的任务已移出内存");
        Assert.Contains(w.B.Notifier.Active, kv => kv.Key == new NotifyKey.File(done[0], 0));
        await WithinAsync(w.B.Engine.ForgetPeerAsync(w.A.D.Id));
        foreach (var id in done)
        {
            Assert.DoesNotContain(w.B.Notifier.Active, kv => kv.Key == new NotifyKey.File(id, 0));
        }
    }

    // ---- AU-D17：改名之后、记为完成之前进程被结束 ----

    [Fact]
    public async Task AU_D17_planned_name_is_stored_before_rename_and_resume_claims_the_renamed_file_instead_of_receiving_it_again()
    {
        using var w = new XferWorld();
        w.AutoAccept();
        string? plannedInStore = null;
        var armed = 1;
        w.B.Storage.AfterCommit = (_, _) =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                plannedInStore = w.B.Store.Unfinished().Single().Files.Single().FinalName;
                throw new IOException("进程被结束");
            }
        };
        var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File("report.pdf", 5_000)]));
        await w.B.AwaitStateAsync(id, TaskState.Interrupted);

        // 改名已完成、任务没有记为完成：与改名之后进程被结束时数据库中的状态相同
        Assert.Equal("report.pdf", plannedInStore);
        Assert.Equal(["report.pdf"], w.B.Storage.FilesIn(DirRef.Default.Instance).Select(kv => kv.Key).ToArray());
        Assert.NotEqual(FileState.Completed, w.B.View(id)!.Task.Files.Single().State);

        Assert.Equal(new ResumeResult.Started(), await Kit.Within(w.B.Engine.ResumeAsync(id)));
        await w.B.AwaitStateAsync(id, TaskState.Completed);
        await w.A.AwaitStateAsync(id, TaskState.Completed);
        Assert.Equal(["report.pdf"], w.B.Storage.FilesIn(DirRef.Default.Instance).Select(kv => kv.Key).ToArray());
        var f = w.B.View(id)!.Task.Files.Single();
        Assert.Equal("report.pdf", f.FinalName);
        Assert.NotNull(f.StoredRef);
    }

    // ---- RV-D1：临时文件就是最终文件（MediaStore） ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RV_D1_when_the_temp_is_the_final_file_resume_claims_it_by_the_temp_ref_even_if_renamed(bool providerRenames)
    {
        using var w = new XferWorld();
        w.AutoAccept();
        w.B.Storage.TempIsFinal = true;
        if (providerRenames)
        {
            // 应用看不到其他来源的同名文件，MediaProvider 自行改名
            w.B.Storage.Rename = n => n.Replace(".pdf", " (1).pdf", StringComparison.Ordinal);
        }

        var armed = 1;
        w.B.Storage.AfterCommit = (_, _) =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                throw new IOException("进程被结束");
            }
        };
        var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File("report.pdf", 5_000)]));
        await w.B.AwaitStateAsync(id, TaskState.Interrupted);
        var temp = w.B.View(id)!.Task.Files.Single().TempRef!.Value.Value;
        var expected = providerRenames ? "report (1).pdf" : "report.pdf";
        Assert.Equal([expected], w.B.Storage.FilesIn(DirRef.Default.Instance).Select(kv => kv.Key).ToArray());

        Assert.Equal(new ResumeResult.Started(), await Kit.Within(w.B.Engine.ResumeAsync(id)));
        await w.B.AwaitStateAsync(id, TaskState.Completed);
        await w.A.AwaitStateAsync(id, TaskState.Completed);

        // 只有一个文件，记录的是实际名称，引用就是临时引用（没有再提交一次）
        Assert.Equal([expected], w.B.Storage.FilesIn(DirRef.Default.Instance).Select(kv => kv.Key).ToArray());
        var f = w.B.View(id)!.Task.Files.Single();
        Assert.Equal(expected, f.FinalName);
        Assert.Equal(temp, f.StoredRef!.Value.Value);
    }

    // ---- RV-D2：提交失败后，续传不认领无关的同名文件 ----

    [Fact]
    public async Task RV_D2_after_a_failed_commit_resume_does_not_claim_an_unrelated_file_with_the_same_name_and_size()
    {
        using var w = new XferWorld();
        w.AutoAccept();
        var fail = 1;
        w.B.Storage.CommitFailure = _ => Interlocked.Exchange(ref fail, 0) == 1 ? "文件被占用" : null;
        var src = w.A.File("report.pdf", 5_000);
        var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [src]));
        await w.B.AwaitStateAsync(id, TaskState.Interrupted);
        var temp = w.B.View(id)!.Task.Files.Single().TempRef!.Value;

        // 之后另一个任务以同名、同大小保存了别的内容；旧的临时文件被 24 h 清理删除
        var other = Bytes.Of(Enumerable.Repeat((byte)0x55, 5_000).ToArray());
        w.B.Storage.PutFile(DirRef.Default.Instance, "report.pdf", other);
        w.B.Storage.RemoveTemp(temp);

        Assert.Equal(new ResumeResult.Started(), await Kit.Within(w.B.Engine.ResumeAsync(id)));
        await w.B.AwaitStateAsync(id, TaskState.Completed);
        var files = w.B.Storage.FilesIn(DirRef.Default.Instance).ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal(other, files["report.pdf"]);
        Assert.Equal(w.A.Content(src), files["report (1).pdf"]);
        Assert.Equal("report (1).pdf", w.B.View(id)!.Task.Files.Single().FinalName);
    }

    // ---- AU-L19：重用已移出内存的任务的 transfer_id ----

    [Fact]
    public async Task AU_L19_offer_reusing_the_id_of_a_task_evicted_from_memory_is_ignored_and_the_stored_record_is_unchanged()
    {
        using var w = new XferWorld(new TransferTimings { SettledKept = 1 });
        w.AutoAccept();
        var done = new List<TransferId>();
        for (var i = 1; i <= 3; i++)
        {
            var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File($"f{i}", 10)]));
            await w.B.AwaitStateAsync(id, TaskState.Completed);
            done.Add(id);
        }

        await Kit.WaitUntilAsync(() => w.B.View(done[0]) is null, "最早的任务已移出内存");
        var before = w.B.Store.Get(done[0]);
        Assert.NotNull(before);
        var s = w.A.D.Manager.GetSession(w.B.D.Id)!;
        s.Send(new FileOffer(done[0], new ValueList<FileEntry>([new FileEntry("evil.bin", 5, "a/b")])));
        await Kit.Settle();
        Assert.Null(w.B.View(done[0]));
        Assert.Equal(before, w.B.Store.Get(done[0]));
    }

    // ---- R6：已移出内存的任务收到续传请求 ----

    [Fact]
    public async Task R6_ResumeRequestForEvictedCompletedReceive_AnsweredFromTaskStore_OtherPeerGetsUnknownTransfer()
    {
        using var w = new XferWorld(new TransferTimings { SettledKept = 1 });
        w.AutoAccept();
        var done = new List<TransferId>();
        for (var i = 1; i <= 3; i++)
        {
            var id = SentId(await w.A.Engine.SendAsync(w.B.D.Id, [w.A.File($"f{i}", 10)]));
            await w.A.AwaitStateAsync(id, TaskState.Completed);
            await w.B.AwaitStateAsync(id, TaskState.Completed);
            done.Add(id);
        }

        await Kit.WaitUntilAsync(() => w.B.View(done[0]) is null, "最早的任务已移出内存");
        var got = new TaskCompletionSource<ProtocolMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        w.A.BeforeDispatch = m =>
        {
            if (m is ResumeState or TransferCancel)
            {
                got.TrySetResult(m);
            }

            return Task.CompletedTask;
        };
        Assert.True(w.A.D.Manager.GetSession(w.B.D.Id)!.Send(new ResumeRequest(done[0])));
        Assert.Equal(
            new ResumeState(done[0], new ValueList<ResumeFileState>([new ResumeFileState(0, ResumeFileStatus.Completed, 0)])),
            await Kit.Within(got.Task));
        // 其他设备不能借用这条记录
        var raw = new TestDevice("R", 5, Kit.Iface("wlan0", 192, 168, 1, 9), w.Net, w.Clock);
        raw.Trusts(w.B.D);
        w.B.D.Trusts(raw);
        var s = Assert.IsType<OpenResult.Ok>(await Kit.Within(raw.Manager.OpenAsync(new Target.Device(w.B.D.Id)))).Session;
        s.Send(new ResumeRequest(done[0]));
        Assert.Equal(new TransferCancel(done[0], TransferCancelReason.UnknownTransfer), await s.Incoming.ReadAsync(Kit.Ct));
    }

    // ---- R8：端口抛出 OperationCanceledException ----

    [Fact]
    public async Task R8_PortThrowsOperationCanceled_TreatedAsCommandFailure_EngineKeepsWorking()
    {
        using var w = new XferWorld();
        using var gate = new ReadGate();
        w.AutoAccept();
        var id = await w.InterruptedTransferAsync(gate);
        w.A.Faults.PendingCancelError = new OperationCanceledException("port");
        await WithinAsync(w.A.Engine.AbandonAsync(id));
        w.A.Faults.PendingCancelError = null;
        gate.Release();
        var next = SentId(await Kit.Within(w.A.Engine.SendAsync(w.B.D.Id, [w.A.File("after", 1_000)])));
        await w.A.AwaitStateAsync(next, TaskState.Completed);
    }
}
