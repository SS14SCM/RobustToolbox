using Robust.Shared.Configuration;
using Robust.Shared.Network;

namespace Robust.Server.Configuration;

/// <summary>
/// A networked configuration manager that controls the replication of
/// console variables between client and server.
/// </summary>
[NotContentImplementable]
public interface IServerNetConfigurationManager : INetConfigurationManager
{
    /// <summary>
    /// Synchronize the CVars marked with <see cref="CVar.REPLICATED"/> with the client.
    /// This needs to be called once during the client connection.
    /// </summary>
    /// <param name="client">Client's NetChannel to sync replicated CVars with.</param>
    void SyncConnectingClient(INetChannel client);

    // SCM-start
    /// <summary>Temporarily override a server performance setting without changing the saved config.</summary>
    void SetPerformanceOverride<T>(CVarDef<T> cvar, T value) where T : struct;

    /// <summary>Restore the settings still controlled by the current performance test.</summary>
    void ResetPerformanceOverrides();

    /// <summary>
    /// Enable profiling temporarily with at least this many log entries.
    /// Pass null to restore settings that the host has not changed in the meantime.
    /// </summary>
    void SetProfilerOverride(int? minimumBufferSize);
    // SCM-end
}
