using System;
using System.Collections.Concurrent; // SCM
using Stopwatch = System.Diagnostics.Stopwatch; // SCM
using System.Threading.Tasks;
using Prometheus;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Physics; // SCM
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Threading; // SCM
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    // SCM-start
    /* SCM - Share read-only fixture snapshots within one parallel serialization pass.
       This code is licensed under AGPLv3. See AGPLv3.txt */
    private readonly ConcurrentDictionary<FixturesComponent, IComponentState> _fixtureSnapshots = new();
    private bool _cacheFixtures;

    // Immutable entries are published to the other workers for this pass only. Collisions just miss.
    private sealed record SharedDelta(GameTick FromTick, EntityState State);
    private readonly SharedDelta?[] _sharedDeltas = new SharedDelta?[4096];
    private bool[]? _shareableStates;
    // SCM-end

    [Dependency] private IRobustSerializer _serializer = default!;

    // SCM-start
    private readonly ParallelOptions _serializeOptions = new();
    private Action<int>? _serializeCallback;

    private sealed class SerializeJob(PvsSystem system) : IParallelRobustJob
    {
        // The first item updates the replay, then one item per session.
        public void Execute(int index) => system.SerializeState(index - 1);
    }
    // SCM-end

    /// <summary>
    /// Get and serialize <see cref="GameState"/> objects for each player. Compressing & sending the states is done later.
    /// </summary>
    private void SerializeStates()
    {
        using var _ = (_serializeHistogram ??= Histogram.WithLabels("Serialize States")).NewTimer(); // SCM
        _oldestAck = GameTick.MaxValue.Value;
        // SCM-start
        _cacheFixtures = _sessions.Length > 1;
        _shareableStates = _cacheFixtures ? _pvsOverride.ShareableStates : null;
        try
        {
            var parallelism = _parallelMgr.PvsParallelCount;
            if (UseCooperativeJobs)
            {
                // The caller participates in serialization. Only the remaining slots need helpers.
                var helpers = Math.Max(0, Math.Min(Environment.ProcessorCount, parallelism) - 1);
                _stateWork.Start(_serializeJob, _sessions.Length + 1, helpers);
                _stateWork.Join();
            }
            else
            {
                _serializeOptions.MaxDegreeOfParallelism = parallelism;
                Parallel.For(-1, _sessions.Length, _serializeOptions, _serializeCallback ??= SerializeState);
            }

            if (_profileWork)
                _serializeReturned = Stopwatch.GetTimestamp();
        }
        finally
        {
            // All workers have joined. The send job only uses the serialized streams.
            if (_shareableStates != null)
            {
                _shareableStates = null;
                Array.Clear(_sharedDeltas);
            }

            _cacheFixtures = false;
            _fixtureSnapshots.Clear();
        }
        // SCM-end
    }

    /// <summary>
    /// Get and serialize a <see cref="GameState"/> for a single session (or update the current replay).
    /// </summary>
    private void SerializeState(int i)
    {
        try
        {
            var guid = i >= 0 ? _sessions[i].Session.UserId.UserId : default;
            ServerGameStateManager.PvsEventSource.Log.WorkStart(_gameTiming.CurTick.Value, i, guid);

            if (i >= 0)
                SerializeSessionState(_sessions[i], i); // SCM
            else
                _replay.Update();

            ServerGameStateManager.PvsEventSource.Log.WorkStop(_gameTiming.CurTick.Value, i, guid);
        }
        catch (Exception e) // Catch EVERY exception
        {
            var source = i >= 0 ? _sessions[i].Session.ToString() : "replays";
            Log.Log(LogLevel.Error, e, $"Caught exception while serializing game state for {source}.");
#if !EXCEPTION_TOLERANCE
            throw;
#endif
        }

        // SCM-start
        if (_profileWork)
            _workSamples[i + 1].Finished = Stopwatch.GetTimestamp();
        // SCM-end
    }

    /// <summary>
    /// Get and serialize a <see cref="GameState"/> for a single session.
    /// </summary>
    private void SerializeSessionState(PvsSession data, int index) // SCM
    {
        // SCM-start
        try
        {
            var allocated = _profileWork ? GC.GetAllocatedBytesForCurrentThread() : 0;
            var start = _profileWork ? Stopwatch.GetTimestamp() : 0;
            var state = ComputeSessionState(data);
            if (_profileWork)
            {
                ref var sample = ref _workSamples[index + 1];
                sample.Compute = Stopwatch.GetTimestamp() - start;
                sample.Full = data.FromTick == GameTick.Zero;
                if (data.LastReceivedAck != GameTick.Zero && data.LastReceivedAck < _gameTiming.CurTick)
                    sample.AckAge = _gameTiming.CurTick.Value - data.LastReceivedAck.Value;

                // Includes resends. Unculled sessions bypass the budget and may retain old counts.
                if (CullingEnabled && !data.DisableCulling)
                    sample.Entering = data.Budget.EnteringSent;
            }

            InterlockedHelper.Min(ref _oldestAck, data.FromTick.Value);
            DebugTools.AssertEqual(data.StateStream, null);

            // PVS benchmarks use dummy sessions.
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            if (data.Session.Channel is not DummyChannel)
            {
                var stream = data.GetStateBuffer();
                if (_profileWork)
                    start = Stopwatch.GetTimestamp();
                _serializer.SerializeDirect(stream, state);
                if (_profileWork)
                {
                    ref var sample = ref _workSamples[index + 1];
                    sample.Write = Stopwatch.GetTimestamp() - start;
                    sample.Wrote = true;
                    sample.RawBytes = int.CreateSaturating(stream.Length);
                }

                data.StateStream = stream;
            }

            if (_profileWork)
                _workSamples[index + 1].Allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        }
        finally
        {
            ClearSessionState(data);
        }
        // SCM-end
    }
}
