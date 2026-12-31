using VivariumSharp.Concurrency;
using Xunit;

namespace VivariumSharp.Tests;

/// <summary>
/// <see cref="AsyncExecutionGate"/> の FIFO 順・対話型トランザクション排他・複数セッション時の非デッドロックを検証します。
/// </summary>
public sealed class AsyncExecutionGateTests
{
    /// <summary>対話型 Tx 所有中に別セッションの要求が先頭で待機しても、所有セッションの後続要求がデッドロックせず完了することを検証します。</summary>
    [Fact]
    public async Task InteractiveTx_OwnerRequestsAndBypass_ProceedPastWaitingOtherSession()
    {
        var gate = new AsyncExecutionGate();

        // セッション 1 が排他ライトゲートを取得して対話型 Tx を開始する。
        using (AsyncExecutionGate.WaitTicket begin = gate.EnqueueTicket(isWrite: true, sessionId: 1, bypassInteractiveTxWait: false, CancellationToken.None))
        {
            await begin.WaitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(gate.TryBeginInteractiveTx(sessionId: 1, txId: 100));
        }

        // セッション 2 の読み取り・書き込みが待機リスト先頭に並ぶ。
        using AsyncExecutionGate.WaitTicket otherRead = gate.EnqueueTicket(isWrite: false, sessionId: 2, bypassInteractiveTxWait: false, CancellationToken.None);
        using AsyncExecutionGate.WaitTicket otherWrite = gate.EnqueueTicket(isWrite: true, sessionId: 2, bypassInteractiveTxWait: false, CancellationToken.None);
        Assert.False(otherRead.WaitAsync().IsCompleted);
        Assert.False(otherWrite.WaitAsync().IsCompleted);

        // セッション 1 のコマンド・クエリ・コミットはセッション 2 を追い越して直列実行できる。
        using (AsyncExecutionGate.WaitTicket ownerCmd = gate.EnqueueTicket(isWrite: true, sessionId: 1, bypassInteractiveTxWait: false, CancellationToken.None))
        {
            await ownerCmd.WaitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        using (AsyncExecutionGate.WaitTicket ownerQuery = gate.EnqueueTicket(isWrite: false, sessionId: 1, bypassInteractiveTxWait: false, CancellationToken.None))
        {
            await ownerQuery.WaitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            gate.EndInteractiveTx(sessionId: 1, txId: 100);
        }

        // Tx 終了後にセッション 2 の待機要求が順次承認される。
        await otherRead.WaitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        otherRead.Dispose();
        await otherWrite.WaitAsync().WaitAsync(TimeSpan.FromSeconds(2));
    }

    /// <summary>対話型 Tx 実行中に別セッションの要求が先行していても bypassInteractiveTxWait 強制ロールバックが割り込めることを検証します。</summary>
    [Fact]
    public async Task InteractiveTx_BypassWaitTicket_CanPreemptWaitingOtherSession()
    {
        var gate = new AsyncExecutionGate();
        using (AsyncExecutionGate.WaitTicket begin = gate.EnqueueTicket(isWrite: true, sessionId: 1, bypassInteractiveTxWait: false, CancellationToken.None))
        {
            await begin.WaitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(gate.TryBeginInteractiveTx(sessionId: 1, txId: 200));
        }

        using AsyncExecutionGate.WaitTicket other = gate.EnqueueTicket(isWrite: false, sessionId: 2, bypassInteractiveTxWait: false, CancellationToken.None);
        using (AsyncExecutionGate.WaitTicket forceRollback = gate.EnqueueTicket(isWrite: true, sessionId: 1, bypassInteractiveTxWait: true, CancellationToken.None))
        {
            await forceRollback.WaitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            gate.EndInteractiveTx(sessionId: 1, txId: 200);
        }

        await other.WaitAsync().WaitAsync(TimeSpan.FromSeconds(2));
    }
}
