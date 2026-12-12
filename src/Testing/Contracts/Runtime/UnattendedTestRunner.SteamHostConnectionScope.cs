using MegaCrit.Sts2.Core.Multiplayer.Transport.Steam;
using Steamworks;
using SteamClient = MegaCrit.Sts2.Core.Multiplayer.Transport.Steam.SteamClient;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private void AssertSteamHostConnectionScope()
    {
        var host = new SteamHost(null!) { _socket = new(41), _isConnected = true };
        var native = new HSteamNetConnection(82);
        SteamNetConnectionStatusChangedCallback_t Event(uint connection, uint listener, ESteamNetworkingConnectionState state) =>
            new() { m_hConn = new(connection), m_info = new() { m_hListenSocket = new(listener), m_eState = state } };
        var connecting = ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting;
        var closed = ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer;
        var incoming = Event(82, 41, connecting);
        var messages = Event(83, 0, connecting);
        var anotherListener = Event(84, 42, connecting);
        if (!SteamHostConnectionScopePatch.Prefix(host, incoming) ||
            SteamHostConnectionScopePatch.Prefix(host, messages) || SteamHostConnectionScopePatch.Prefix(host, anotherListener))
            throw new InvalidOperationException("Host listener ownership mismatch");

        // An unfiltered host would enter SteamMatchmaking/AcceptConnection here.
        // Call the patched game method itself with no Steam service in this fixture.
        host.OnNetStatusChanged(messages);
        host._connections.Add(new() { conn = native });
        if (!SteamHostConnectionScopePatch.Prefix(host, Event(82, 0, closed)) ||
            SteamHostConnectionScopePatch.Prefix(host, Event(83, 0, closed)))
            throw new InvalidOperationException("Existing connection cleanup ownership mismatch");
        host.OnNetStatusChanged(Event(83, 0, closed));
        if (host._connections.Count != 1 || host._connections[0].conn != native)
            throw new InvalidOperationException("Foreign closure changed game connection roster");
        host._isConnected = false;
        if (SteamHostConnectionScopePatch.Prefix(host, incoming))
            throw new InvalidOperationException("Inactive host consumed a callback");
        if (!SteamClient.IsOwnConnection(82, 82) || SteamClient.IsOwnConnection(82, 83))
            throw new InvalidOperationException("Game client's handle guard changed");
        _completedChecks.Add("Steam:patched-host:foreign-connect-and-close-ignored:game-listener-and-existing-handles-accepted:client-scope");
    }
}
