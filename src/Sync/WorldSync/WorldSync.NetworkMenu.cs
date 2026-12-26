using System.Net;
using SeamlessCoop.MultiplayerModUI.Connection;

namespace SeamlessCoop
{
    public partial class WorldSync
    {
        private IPEndPoint BuildEndpoint(string ipText, int port)
        {
            if (port <= 0 || port > 65535) port = 1234;
            if (!IPAddress.TryParse(ipText, out var ip))
            {
                ip = IPAddress.Loopback;
            }
            return new IPEndPoint(ip, port);
        }

        // TCP is only used by the same-machine integration harness.
        private static IPEndPoint BuildHostBindEndpoint(int port)
        {
            if (port <= 0 || port > 65535) port = 1234;
            return new IPEndPoint(IPAddress.Loopback, port);
        }

        public void StartHostFromMenu(string ipText, int port)
        {
            var ep = BuildHostBindEndpoint(port);
            StartHostWithEndpoint(ep);
        }

        public void StartClientFromMenu(string ipText, int port)
        {
            var ep = BuildEndpoint(ipText, port);
            StartClientWithEndpoint(ep);
        }

        internal void StartSteamHostFromMenu(
            int hostPort,
            SteamConnect.SteamLobbyVisibility visibility)
        {
            StartHostWithSteamTransport(hostPort, visibility);
        }

        public void StartSteamClientFromMenu(ulong hostSteamId)
        {
            StartClientWithSteamTransport(hostSteamId);
        }

        // Called on the game thread. Transport ownership ends immediately,
        // even while a disconnected guest is still counting down to the title
        // screen. Keep the client save guard intact until normal world teardown.
        internal static void ReleaseNetworkSession(NetNode? node)
        {
            if (node == null) return;
            RunResume.Released(node);
            try { node.Dispose(); }
            finally
            {
                if (ReferenceEquals(LobbySession.NetRef, node)) LobbySession.NetRef = null;
                Interlocked.CompareExchange(ref _net, null, node);
                CoopAssist.Leave(node);
            }
        }

        private void StartHostCore(Action createHost)
        {
            if (_netRole == NetRole.Client)
            {
                var localUser = dc.Main.Class.ME?.user ?? game?.user;
                if (localUser != null)
                    GameDataSync.RestoreOriginalUserState(localUser, clearRemote: true);
                GameDataSync.SwapToLocalSerializerSync();
            }

            ReleaseNetworkSession(_net);
            ResetNetworkState();
            createHost();
            // Publish the newly-created node immediately. Its accept/connect loops start inside the
            // factory, so delaying NetRef until after other setup left a small window where valid
            // early callbacks were treated as belonging to no/currently-superseded session.
            LobbySession.NetRef = _net;
            _netRole = NetRole.Host;
            _net?.PublishEnemyHealth(LobbySession.LoadHostHealth());
            CoopAssist.Publish(_net);
            LobbySession.SetRole(_netRole);
            ConnectionUI.NotifyConnectionsChanged();
        }

        private void StartHostWithEndpoint(IPEndPoint ep)
        {
            StartHostCore(() => _net = NetNode.CreateHost(Logger, ep));
            var lep = _net?.ListenerEndpoint;
            if (lep != null)
                Logger.Information($"[NetMod] Host listening at {lep.Address}:{lep.Port}");
        }

        private void StartClientCore(Action createClient)
        {
            ReleaseNetworkSession(_net);
            var main = dc.Main.Class.ME;
            if (main?.user != null)
                GameDataSync.RestoreOriginalUserState(main.user, true);
            ResetNetworkState();
            createClient();
            // Publish before UI setup for the same reason as the host path: the background
            // connection loop is already active when the factory returns.
            LobbySession.NetRef = _net;
            _netRole = NetRole.Client;
            LobbySession.SetRole(_netRole);
            ConnectionUI.NotifyConnectionsChanged();
        }

        private void StartClientWithEndpoint(IPEndPoint ep)
        {
            StartClientCore(() => _net = NetNode.CreateClient(Logger, ep));
            Logger.Information($"[NetMod] Client connecting to {ep.Address}:{ep.Port}");
        }

        private void StartHostWithSteamTransport(
            int hostPort,
            SteamConnect.SteamLobbyVisibility visibility)
        {
            if (!_ready)
            {
                Logger.Warning("[NetMod] Steam host start rejected: OnGameEndInit not yet run");
                return;
            }
            StartHostCore(() => _net = NetNode.CreateSteamHost(Logger, hostPort, visibility));
            var lobby = _net?.HostLobbyResult;
            if (lobby?.Success == true)
            {
                Logger.Information(
                    "[NetMod] Host started with Steam P2P transport lobbyId={LobbyId}",
                    lobby.LobbyId);
            }
            else
            {
                Logger.Warning(
                    "[NetMod] Steam host worker/lobby did not start: {Error}",
                    lobby?.Error ?? "No worker startup result");
            }
        }

        private void StartClientWithSteamTransport(ulong hostSteamId)
        {
            if (!_ready)
            {
                Logger.Warning("[NetMod] Steam client start rejected: OnGameEndInit not yet run");
                return;
            }
            StartClientCore(() => _net = NetNode.CreateSteamClient(Logger, hostSteamId));
            Logger.Information("[NetMod] Client connecting via Steam P2P to hostSteamId={HostSteamId}", hostSteamId);
        }

        public void StopNetworkFromMenu()
        {
            var roleBeforeStop = _netRole;
            var node = _net;
            try
            {
                if (LobbySession.IsInActualRun() && game is { destroyed: false })
                    SharedProgress.Checkpoint(game.user, localOnly: true);
                if (roleBeforeStop == NetRole.Client)
                {
                    Logger.Information("[NetMod] Disconnecting client from host...");
                    node?.SendControlAndFlush("BYE", 500);
                    var localUser = dc.Main.Class.ME?.user ?? game?.user;
                    if (localUser != null)
                        GameDataSync.RestoreOriginalUserState(localUser, clearRemote: true);
                    GameDataSync.SwapToLocalSerializerSync();
                }
                else if (roleBeforeStop == NetRole.Host)
                {
                    Logger.Information("[NetMod] Disposing host server...");
                    node?.SendControlAndFlush("KICK", 500);
                }
            }
            finally
            {
                ReleaseNetworkSession(node);
            }

            ResetNetworkState();
            _netRole = NetRole.None;
            LobbySession.SetRole(_netRole);
            ConnectionUI.NotifyConnectionsChanged();
        }
    }
}
