using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using MegaCrit.Sts2.Core.Multiplayer;
using SteamClient = MegaCrit.Sts2.Core.Multiplayer.Transport.Steam.SteamClient;
using SteamHost = MegaCrit.Sts2.Core.Multiplayer.Transport.Steam.SteamHost;
using MegaCrit.Sts2.Core.Runs;
using Steamworks;

namespace CombatSolver;

// Main-thread room lifetime. Only discovery can see unmodded participants.
internal abstract class TeamAdviceTransport : IDisposable
{
    protected readonly ulong Self;
    protected readonly string Instance = Guid.NewGuid().ToString("N");
    private readonly Func<ulong[]> _roomMembers;
    private readonly Dictionary<ulong, (string Instance, long LastSequence)> _received = [];
    protected bool Closed;

    protected TeamAdviceTransport(ulong self, Func<ulong[]> roomMembers)
        => (Self, _roomMembers) = (self, roomMembers);

    protected sealed record Endpoint(string Instance, int Port = 0, bool Pending = false);
    internal string? LegacyInstance(ulong peer) => Discover(peer) is { Pending: false } ep ? ep.Instance : null;
    protected abstract Endpoint? Discover(ulong member);
    protected abstract SendResult Send(ulong peer, Endpoint endpoint, byte[] data, long sequence);
    protected abstract IEnumerable<(ulong Peer, byte[] Data)> Drain(ulong[] members);
    public abstract void Dispose();

    private ulong[] Members()
    {
        if (Closed) return [];
        ulong[] members = _roomMembers();
        return members.Length is >= 2 and <= 4 && members.Contains(Self) ? members : [];
    }

    public ulong[] Peers => Members().Where(id => id != Self && Discover(id) != null).ToArray();

    public bool TrySend(TeamAdviceEnvelope advice)
        => SendAdvice(advice).Status == SendStatus.Sent;

    internal enum SendStatus
    {
        Sent, RoomUnavailable, InvalidRecipient, PeerLeft, PeerNotReady, InvalidRoute,
        FrameTooLarge, SteamRejected, SocketFailure, SessionFailed
    }

    internal readonly record struct SendResult(SendStatus Status, EResult? SteamResult = null,
        int? EndReason = null, string? Detail = null);

    internal event Action<ulong, long, SendResult>? SessionFailed;
    protected void ReportSessionFailure(ulong peer, long sequence, SendResult result) =>
        SessionFailed?.Invoke(peer, sequence, result);

    internal SendResult SendAdvice(TeamAdviceEnvelope advice)
    {
        ulong[] members = Members();
        ulong peer = advice.Recipient;
        if (members.Length == 0) return new(SendStatus.RoomUnavailable);
        if (peer == Self || peer == 0) return new(SendStatus.InvalidRecipient);
        if (!members.Contains(peer)) return new(SendStatus.PeerLeft);
        if (Discover(peer) is not { } endpoint) return new(SendStatus.PeerNotReady);
        if (advice.Version == TeamAdviceProtocol.PendingVersion && !endpoint.Pending)
            return new(SendStatus.PeerNotReady);
        byte[]? bytes = TeamAdviceProtocol.Encode(advice, Instance, endpoint.Instance, members, out var reason);
        if (bytes == null)
            return new(reason == "invalid-envelope" ? SendStatus.InvalidRoute : SendStatus.FrameTooLarge, Detail: reason);
        return Send(peer, endpoint, bytes, advice.Sequence);
    }

    public ReceivedTeamAdvice[] Poll(string battleId, string root)
    {
        ulong[] members = Members();
        if (members.Length == 0) return [];
        List<ReceivedTeamAdvice> result = [];
        foreach ((ulong peer, byte[] data) in Drain(members))
        {
            if (peer == Self || !members.Contains(peer) || Discover(peer) is not { } endpoint) continue;
            var advice = TeamAdviceProtocol.Decode(data, endpoint.Instance, Instance, Self, members, battleId, root, out var reason);
            if (advice == null)
            {
                TeamShareLog.Write($"stage=packet-rejected seat={Array.IndexOf(members, peer) + 1} reason={reason}", true);
                continue;
            }
            if (advice.Version == TeamAdviceProtocol.PendingVersion && !endpoint.Pending) continue;
            if (_received.TryGetValue(peer, out var last) && last.Instance == endpoint.Instance &&
                advice.Sequence <= last.LastSequence) continue;
            _received[peer] = (endpoint.Instance, advice.Sequence);
            TeamShareLog.Write($"stage=packet-received seq={advice.Sequence} seat={Array.IndexOf(members, peer) + 1} actions={advice.Actions.Length}");
            result.Add(new(peer, advice));
        }
        return result.ToArray();
    }

    public static TeamAdviceTransport? OpenCurrentRoom()
    {
        var manager = RunManager.Instance;
        var service = manager.NetService;
        if (!manager.IsInProgress || service?.IsConnected != true) return null;
        CSteamID? CurrentLobby() => service switch
        {
            NetClientGameService { NetClient: SteamClient client } => client.LobbyId,
            NetHostGameService { NetHost: SteamHost host } => host.LobbyId,
            _ => null
        };
        if (CurrentLobby() is not { } lobby || service.NetId != SteamUser.GetSteamID().m_SteamID) return null;

        ulong[] CurrentMembers() => ReferenceEquals(manager.NetService, service)
            && service.IsConnected && CurrentLobby() == lobby
            ? manager.DebugOnlyGetState()?.Players.Select(p => p.NetId).ToArray() ?? [] : [];
        if (CurrentMembers().Length is < 2 or > 4) return null;
        return new SteamRoom(lobby, service.NetId, CurrentMembers);
    }

    // Explicitly opt-in, same-machine ENet integration fixture. No default path or LAN discovery.
    public static TeamAdviceTransport OpenLoopback(string directory, ulong self, ulong[] roomMembers)
    {
        ulong[] members = roomMembers.Distinct().ToArray();
        if (members.Length is < 2 or > 4 || !members.Contains(self) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("Expected an isolated absolute room directory and 2–4 distinct members including self.");
        return new LocalRoom(directory, self, members);
    }

    private sealed class SteamRoom : TeamAdviceTransport
    {
        // The v4 channel remains discoverable by older peers. Pending
        // capability is valid only for the exact same room instance.
        private const string PendingKey = "combatsolver.advice.v5";
        private const string Key = "combatsolver.advice.v4";
        private const int Channel = 0x43534134;
        private readonly CSteamID _lobby;
        private readonly Callback<SteamNetworkingMessagesSessionRequest_t> _requests;
        private readonly Callback<SteamNetworkingMessagesSessionFailed_t> _failures;
        private readonly Dictionary<ulong, long> _latestQueued = [];
        private readonly nint[] _batch = new nint[8];

        internal SteamRoom(CSteamID lobby, ulong self, Func<ulong[]> members) : base(self, members)
        {
            _lobby = lobby;
            SteamMatchmaking.SetLobbyMemberData(_lobby, Key, Instance);
            SteamMatchmaking.SetLobbyMemberData(_lobby, PendingKey, Instance);
            _requests = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(request =>
            {
                ulong sender = request.m_identityRemote.GetSteamID64();
                if (sender != Self && Members().Contains(sender) && Discover(sender) != null)
                {
                    bool accepted = SteamNetworkingMessages.AcceptSessionWithUser(ref request.m_identityRemote);
                    TeamShareLog.Write($"stage=steam-session-request accepted={accepted}", !accepted);
                }
            });
            _failures = Callback<SteamNetworkingMessagesSessionFailed_t>.Create(OnSessionFailed);
        }

        private void OnSessionFailed(SteamNetworkingMessagesSessionFailed_t failure)
        {
            var identity = failure.m_info.m_identityRemote;
            ulong peer = identity.GetSteamID64();
            if (Closed || !_latestQueued.TryGetValue(peer, out long sequence)) return;
            var current = SteamNetworkingMessages.GetSessionConnectionInfo(ref identity, out _, out _);
            int reason = failure.m_info.m_eEndReason;
            TeamShareLog.Write($"stage=steam-session-failed lastQueuedSeq={sequence} endReason={reason} currentState={current}", true);
            // A queued callback for an earlier broken session can arrive after a new send restarted it.
            if (current is ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting
                or ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_FindingRoute
                or ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected) return;
            _latestQueued.Remove(peer);
            ReportSessionFailure(peer, sequence, new(SendStatus.SessionFailed, EndReason: reason));
        }

        protected override Endpoint? Discover(ulong member)
        {
            var peer = new CSteamID(member);
            for (int i = 0, n = SteamMatchmaking.GetNumLobbyMembers(_lobby); i < n; i++)
            {
                if (SteamMatchmaking.GetLobbyMemberByIndex(_lobby, i) != peer) continue;
                string value = SteamMatchmaking.GetLobbyMemberData(_lobby, peer, Key);
                return Guid.TryParseExact(value, "N", out _) ? new(value, Pending: SteamMatchmaking.GetLobbyMemberData(_lobby, peer, PendingKey) == value) : null;
            }
            return null;
        }

        protected override unsafe SendResult Send(ulong peer, Endpoint endpoint, byte[] data, long sequence)
        {
            SteamNetworkingIdentity identity = default;
            identity.SetSteamID64(peer);
            const int flags = Constants.k_nSteamNetworkingSend_Reliable | Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession;
            EResult result;
            fixed (byte* pointer = data)
                result = SteamNetworkingMessages.SendMessageToUser(ref identity, (nint)pointer, (uint)data.Length, flags, Channel);
            if (result == EResult.k_EResultOK)
            {
                _latestQueued[peer] = sequence;
                return new(SendStatus.Sent, result);
            }
            var state = SteamNetworkingMessages.GetSessionConnectionInfo(ref identity, out var info, out _);
            return new(SendStatus.SteamRejected, result, info.m_eEndReason, state.ToString());
        }

        protected override IEnumerable<(ulong Peer, byte[] Data)> Drain(ulong[] members)
        {
            int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(Channel, _batch, _batch.Length);
            List<(ulong, byte[])> packets = [];
            for (int i = 0; i < count; i++)
            {
                try
                {
                    var message = SteamNetworkingMessage_t.FromIntPtr(_batch[i]);
                    ulong peer = message.m_identityPeer.GetSteamID64();
                    if (message.m_cbSize is > 0 and <= TeamAdviceProtocol.MaxBytes && members.Contains(peer))
                    {
                        byte[] data = new byte[message.m_cbSize];
                        Marshal.Copy(message.m_pData, data, 0, data.Length);
                        packets.Add((peer, data));
                    }
                }
                finally { SteamNetworkingMessage_t.Release(_batch[i]); }
            }
            return packets;
        }

        public override void Dispose()
        {
            if (Closed) return;
            Closed = true;
            _requests.Dispose();
            _failures.Dispose();
            if (SteamMatchmaking.GetLobbyMemberData(_lobby, new CSteamID(Self), PendingKey) == Instance)
                SteamMatchmaking.SetLobbyMemberData(_lobby, PendingKey, "");
            if (SteamMatchmaking.GetLobbyMemberData(_lobby, new CSteamID(Self), Key) == Instance)
                SteamMatchmaking.SetLobbyMemberData(_lobby, Key, "");
        }
    }

    private sealed class LocalRoom : TeamAdviceTransport
    {
        private readonly UdpClient _socket;
        private readonly string _directory;
        private string Registration(ulong member) => Path.Combine(_directory, $"{member}.advice-v4");

        internal LocalRoom(string directory, ulong self, ulong[] members) : base(self, () => members)
        {
            _directory = directory;
            Directory.CreateDirectory(directory);
            _socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            string temporary = Path.Combine(directory, Instance);
            try
            {
                int port = ((IPEndPoint)_socket.Client.LocalEndPoint!).Port;
                File.WriteAllText(temporary, $"{Instance}:{port}");
                File.Move(temporary, Registration(self), true);
                File.WriteAllText(Registration(self) + ".pending", Instance);
            }
            catch { _socket.Dispose(); throw; }
            finally { File.Delete(temporary); }
        }

        protected override Endpoint? Discover(ulong member)
        {
            string line;
            string? pending;
            try
            {
                line = File.ReadAllText(Registration(member));
                var path = Registration(member) + ".pending";
                pending = File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            string[] parts = line.Split(':');
            return parts.Length == 2 && Guid.TryParseExact(parts[0], "N", out _) &&
                int.TryParse(parts[1], out int port) && port is > 0 and <= 65535 ? new(parts[0], port, pending == parts[0]) : null;
        }

        protected override SendResult Send(ulong peer, Endpoint endpoint, byte[] data, long sequence)
        {
            try
            {
                int sent = _socket.Send(data, data.Length, new IPEndPoint(IPAddress.Loopback, endpoint.Port));
                return sent == data.Length ? new(SendStatus.Sent) : new(SendStatus.SocketFailure, Detail: "short-datagram");
            }
            catch (SocketException error) { return new(SendStatus.SocketFailure, Detail: error.SocketErrorCode.ToString()); }
        }

        protected override IEnumerable<(ulong Peer, byte[] Data)> Drain(ulong[] members)
        {
            for (int count = 0; count < 8 && _socket.Client.Poll(0, SelectMode.SelectRead); count++)
            {
                IPEndPoint source = new(IPAddress.Any, 0);
                byte[] data = _socket.Receive(ref source);
                if (!source.Address.Equals(IPAddress.Loopback) || data.Length > TeamAdviceProtocol.MaxBytes) continue;
                foreach (ulong id in members)
                    if (id != Self && Discover(id)?.Port == source.Port) { yield return (id, data); break; }
            }
        }

        public override void Dispose()
        {
            if (Closed) return;
            Closed = true;
            _socket.Dispose();
            if (Discover(Self)?.Instance == Instance)
            {
                File.Delete(Registration(Self) + ".pending");
                File.Delete(Registration(Self));
            }
        }
    }
}
