using MegaCrit.Sts2.Core.Multiplayer.Transport.Steam;
using Steamworks;
using STS2RitsuLib.Patching.Models;

namespace CombatSolver;

// Steam dispatches connection status changes process-wide. The same remote player
// can own both the original game connection and a separate Steam Messages session.
internal sealed class SteamHostConnectionScopePatch : IPatchMethod
{
    public static string PatchId => "combat_solver_steam_host_connection_scope";
    public static string Description => "将 Steam 主机状态回调限定为本游戏房间的连接";
    public static ModPatchTarget[] GetTargets() => [
        new(typeof(SteamHost), "OnNetStatusChanged", [typeof(SteamNetConnectionStatusChangedCallback_t)])
    ];

    public static bool Prefix(SteamHost __instance, SteamNetConnectionStatusChangedCallback_t __0)
    {
        if (!__instance.IsConnected || __0.m_hConn == HSteamNetConnection.Invalid) return false;
        if (__instance._socket != HSteamListenSocket.Invalid && __0.m_info.m_hListenSocket == __instance._socket)
            return true;
        foreach (var client in __instance._connections)
            if (client.conn == __0.m_hConn) return true;
        return false;
    }
}
