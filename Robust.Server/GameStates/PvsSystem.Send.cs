using System;
using Prometheus;
using Robust.Shared.Log;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    /// <summary>
    /// Compress and send game states to connected clients.
    /// </summary>
    private void SendStates()
    {
        DebugTools.AssertNull(_sendTask);
        _sendTick = _gameTiming.CurTick;
        // SCM-start
        if (_sendJob.Count == 0)
            return;
        // SCM-end

        if (_async)
        {
            _sendTask = StartPvsJob(_sendWork, _sendJob, _sendJob.Count); // SCM
            return;
        }

        using var _ = (_sendHistogram ??= Histogram.WithLabels("Send States")).NewTimer(); // SCM
        _parallelManager.ProcessNow(_sendJob, _sendJob.Count);
    }

    private void SendSessionState(PvsSession data, ZStdCompressionContext ctx, GameTick sendTick)
    {
        try
        {
            // PVS benchmarks use dummy sessions.
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            if (data.Session.Channel is not DummyChannel)
            {
                DebugTools.AssertNotEqual(data.StateStream, null);
                var msg = new MsgState
                {
                    StateStream = data.StateStream,
                    ForceSendReliably = data.ForceSendReliably,
                    CompressionContext = ctx
                };

                _netMan.ServerSendMessage(msg, data.Session.Channel);
                if (msg.ShouldSendReliably())
                {
                    data.RequestedFull = false;
                    data.LastReceivedAck = sendTick;
                    lock (PendingAcks)
                    {
                        PendingAcks.Add(data.Session);
                    }
                }
            }
            else
            {
                // Always "ack" dummy sessions.
                data.LastReceivedAck = sendTick;
                data.RequestedFull = false;
                lock (PendingAcks)
                {
                    PendingAcks.Add(data.Session);
                }
            }
        }
        finally
        {
            // A stream left undisposed after a throw kills the server from its finalizer.
            data.StateStream?.Dispose();
            data.StateStream = null;
        }
    }

    // SCM-start
    private sealed class PvsSendJob(PvsSystem pvs) : IParallelRobustJob
    {
        private readonly PvsSystem _pvs = pvs;
        public int BatchSize => 1;
        // SCM-end
        public int Count => _pvs._sessions.Length;

        public void Execute(int index)
        {
            var data = _pvs._sessions[index];
            var resource = _pvs._threadResourcesPool.Get();

            try
            {
                _pvs.SendSessionState(data, resource.CompressionContext, _pvs._sendTick);
            }
            catch (Exception e)
            {
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while sending mail for {data.Session}.");
#if !EXCEPTION_TOLERANCE
                throw;
#endif
            }
            finally
            {
                _pvs._threadResourcesPool.Return(resource);
            }
        }
    }
}
