using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace LanBeam
{
    public class NetworkDiscovery : IDisposable
    {
        private static readonly IPAddress MulticastAddr = IPAddress.Parse("239.255.42.99");
        private readonly AppSettings _settings;
        private readonly string _peersFilePath;
        private readonly object _peersLock = new object();
        private readonly Dictionary<string, PeerInfo> _peers = new Dictionary<string, PeerInfo>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _lastHelloSentMs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _lastTcpProbeMs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private UdpClient _rxClient;
        private UdpClient _txClient;
        private Thread _rxThread;
        private Thread _txThread;
        private volatile bool _running;
        private volatile bool _arpScanRunning;

        public event Action PeersChanged;

        public NetworkDiscovery(AppSettings settings, string configDir)
        {
            _settings = settings;
            _peersFilePath = string.IsNullOrEmpty(configDir) ? "" : Path.Combine(configDir, "peers.json");
        }

        public static long UnixNowMs()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        public List<NetworkInterfaceSnapshot> GetActiveInterfaces()
        {
            var list = new List<NetworkInterfaceSnapshot>();
            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    NetworkInterface nic = nics[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    string descLower = (nic.Description ?? "").ToLowerInvariant();
                    string nameLower = (nic.Name ?? "").ToLowerInvariant();
                    bool isVirtual = descLower.Contains("virtual") || descLower.Contains("vmware") ||
                                     descLower.Contains("vbox") || descLower.Contains("hyper-v") ||
                                     descLower.Contains("wireguard") || descLower.Contains("wintun") ||
                                     descLower.Contains("tap-") || descLower.Contains("vpn") ||
                                     nameLower.Contains("wsl") || nameLower.Contains("vethernet") ||
                                     nameLower.Contains("tailscale") || nameLower.Contains("zerotier");

                    IPInterfaceProperties props = nic.GetIPProperties();
                    UnicastIPAddressInformationCollection addrs = props.UnicastAddresses;
                    for (int j = 0; j < addrs.Count; j++)
                    {
                        UnicastIPAddressInformation ua = addrs[j];
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        byte[] ipBytes = ua.Address.GetAddressBytes();
                        if (ipBytes[0] == 127 || (ipBytes[0] == 169 && ipBytes[1] == 254)) continue;

                        string bcast = "255.255.255.255";
                        if (ua.IPv4Mask != null)
                        {
                            byte[] maskBytes = ua.IPv4Mask.GetAddressBytes();
                            byte[] bBytes = new byte[4];
                            for (int b = 0; b < 4; b++)
                            {
                                bBytes[b] = (byte)(ipBytes[b] | (byte)~maskBytes[b]);
                            }
                            bcast = new IPAddress(bBytes).ToString();
                        }

                        string typeLabel = "LAN";
                        if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) typeLabel = "Wi-Fi";
                        else if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                                 nic.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet ||
                                 nic.NetworkInterfaceType == NetworkInterfaceType.FastEthernetT ||
                                 nic.NetworkInterfaceType == NetworkInterfaceType.FastEthernetFx) typeLabel = "Ethernet";
                        else if (isVirtual) typeLabel = "Virtual";

                        int speedMbps = 0;
                        if (nic.Speed > 0 && nic.Speed < 100000000000L)
                        {
                            speedMbps = (int)(nic.Speed / 1000000L);
                        }

                        var snap = new NetworkInterfaceSnapshot
                        {
                            Name = nic.Name,
                            Type = isVirtual ? "Virtual" : typeLabel,
                            Ip = ua.Address.ToString(),
                            Broadcast = bcast,
                            SpeedMbps = speedMbps
                        };
                        list.Add(snap);
                    }
                }
            }
            catch { }

            list.Sort(delegate(NetworkInterfaceSnapshot a, NetworkInterfaceSnapshot b)
            {
                int ra = RankType(a.Type);
                int rb = RankType(b.Type);
                if (ra != rb) return ra.CompareTo(rb);
                return b.SpeedMbps.CompareTo(a.SpeedMbps);
            });
            return list;
        }

        private static int RankType(string t)
        {
            if (t == "Ethernet") return 0;
            if (t == "Wi-Fi") return 1;
            if (t == "LAN") return 2;
            return 3;
        }

        public DiscoveryBeacon BuildLocalBeacon()
        {
            List<NetworkInterfaceSnapshot> nics = GetActiveInterfaces();
            var ips = new List<string>();
            int bestSpeed = 0;
            string bestType = "LAN";

            for (int i = 0; i < nics.Count; i++)
            {
                if (nics[i].Type == "Virtual") continue;
                if (!ips.Contains(nics[i].Ip)) ips.Add(nics[i].Ip);
                if (bestSpeed == 0 || nics[i].SpeedMbps > bestSpeed)
                {
                    bestSpeed = nics[i].SpeedMbps;
                    bestType = nics[i].Type;
                }
            }

            if (ips.Count == 0)
            {
                for (int i = 0; i < nics.Count; i++)
                {
                    if (!ips.Contains(nics[i].Ip)) ips.Add(nics[i].Ip);
                    if (i == 0)
                    {
                        bestSpeed = nics[i].SpeedMbps;
                        bestType = nics[i].Type;
                    }
                }
            }

            return new DiscoveryBeacon
            {
                Id = _settings.DeviceId,
                Name = _settings.DeviceName,
                Ips = ips,
                ControlPort = _settings.ControlPort,
                DataPort = _settings.DataPort,
                LinkSpeedMbps = bestSpeed,
                LinkType = bestType,
                Os = "Windows",
                Version = "1.0"
            };
        }

        public void Start()
        {
            if (_running) return;
            _running = true;

            LoadSavedPeers();

            try
            {
                _rxClient = new UdpClient();
                _rxClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _rxClient.ExclusiveAddressUse = false;
                _rxClient.EnableBroadcast = true;
                _rxClient.Client.Bind(new IPEndPoint(IPAddress.Any, _settings.DiscoveryPort));

                List<NetworkInterfaceSnapshot> nics = GetActiveInterfaces();
                for (int i = 0; i < nics.Count; i++)
                {
                    try
                    {
                        _rxClient.JoinMulticastGroup(MulticastAddr, IPAddress.Parse(nics[i].Ip));
                    }
                    catch { }
                }
                try { _rxClient.JoinMulticastGroup(MulticastAddr); } catch { }
            }
            catch { }

            try
            {
                _txClient = new UdpClient();
                _txClient.EnableBroadcast = true;
                _txClient.MulticastLoopback = false;
            }
            catch { }

            _rxThread = new Thread(ReceiveLoop);
            _rxThread.IsBackground = true;
            _rxThread.Name = "LanBeam-DiscoveryRx";
            _rxThread.Start();

            _txThread = new Thread(BroadcastLoop);
            _txThread.IsBackground = true;
            _txThread.Name = "LanBeam-DiscoveryTx";
            _txThread.Start();

            // Probe saved peers & ARP LAN neighbors immediately on startup
            ProbeKnownPeersAsync();
            ScanArpNeighborsAsync();
        }

        public void BroadcastNow()
        {
            if (!_running) return;
            try
            {
                DiscoveryBeacon beacon = BuildLocalBeacon();
                byte[] payload = Encoding.UTF8.GetBytes(JsonHelper.Serialize(beacon));
                List<NetworkInterfaceSnapshot> nics = GetActiveInterfaces();

                // Per-NIC bound send so VPN / virtual adapters do not hijack LAN broadcasts
                for (int i = 0; i < nics.Count; i++)
                {
                    if (nics[i].Type == "Virtual") continue;
                    SendBeaconOnNic(nics[i], payload);
                }

                // Fallback unbound broadcast
                if (_txClient != null)
                {
                    var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    targets.Add("255.255.255.255");
                    targets.Add(MulticastAddr.ToString());
                    for (int i = 0; i < nics.Count; i++)
                    {
                        if (!string.IsNullOrEmpty(nics[i].Broadcast)) targets.Add(nics[i].Broadcast);
                    }
                    foreach (string target in targets)
                    {
                        try
                        {
                            var ep = new IPEndPoint(IPAddress.Parse(target), _settings.DiscoveryPort);
                            _txClient.Send(payload, payload.Length, ep);
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        private void SendBeaconOnNic(NetworkInterfaceSnapshot nic, byte[] payload)
        {
            UdpClient nicClient = null;
            try
            {
                IPAddress localIp = IPAddress.Parse(nic.Ip);
                nicClient = new UdpClient(new IPEndPoint(localIp, 0));
                nicClient.EnableBroadcast = true;
                nicClient.MulticastLoopback = false;
                try
                {
                    nicClient.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, localIp.GetAddressBytes());
                }
                catch { }

                if (!string.IsNullOrEmpty(nic.Broadcast))
                {
                    try { nicClient.Send(payload, payload.Length, new IPEndPoint(IPAddress.Parse(nic.Broadcast), _settings.DiscoveryPort)); } catch { }
                }
                try { nicClient.Send(payload, payload.Length, new IPEndPoint(IPAddress.Broadcast, _settings.DiscoveryPort)); } catch { }
                try { nicClient.Send(payload, payload.Length, new IPEndPoint(MulticastAddr, _settings.DiscoveryPort)); } catch { }
            }
            catch { }
            finally
            {
                if (nicClient != null)
                {
                    try { nicClient.Close(); } catch { }
                }
            }
        }

        private void BroadcastLoop()
        {
            int tick = 0;
            while (_running)
            {
                BroadcastNow();
                PruneOrProbeStalePeers();

                // Every ~4.5s, probe any offline known peers over TCP so silent reconnects happen automatically
                if (tick % 3 == 0)
                {
                    ProbeOfflinePeersAsync();
                }
                tick++;

                for (int i = 0; i < 15 && _running; i++)
                {
                    Thread.Sleep(100);
                }
            }
        }

        private void ReceiveLoop()
        {
            while (_running && _rxClient != null)
            {
                try
                {
                    IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = _rxClient.Receive(ref remote);
                    string json = Encoding.UTF8.GetString(data);
                    DiscoveryBeacon beacon = JsonHelper.Deserialize<DiscoveryBeacon>(json);
                    if (beacon == null || beacon.Proto != "lanbeam-v1") continue;
                    if (string.IsNullOrEmpty(beacon.Id) || beacon.Id == _settings.DeviceId) continue;

                    UpsertPeerFromBeacon(beacon, remote.Address.ToString(), false, "lan");
                }
                catch (SocketException)
                {
                    if (!_running) break;
                    Thread.Sleep(200);
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(200);
                }
            }
        }

        public PeerInfo UpsertPeerFromBeacon(DiscoveryBeacon beacon, string sourceIp, bool manual, string discoveryMode)
        {
            if (beacon == null || string.IsNullOrEmpty(beacon.Id) || beacon.Id == _settings.DeviceId) return null;

            long now = UnixNowMs();
            bool changed = false;
            bool shouldHello = false;
            bool shouldSave = false;
            PeerInfo result;

            string preferredIp = PickBestPeerIp(beacon.Ips, sourceIp);

            lock (_peersLock)
            {
                PeerInfo existing;
                if (!_peers.TryGetValue(beacon.Id, out existing))
                {
                    existing = new PeerInfo();
                    existing.Id = beacon.Id;
                    _peers[beacon.Id] = existing;
                    changed = true;
                    shouldHello = true;
                    shouldSave = true;
                }

                if (!existing.Online)
                {
                    changed = true;
                    shouldHello = true;
                }

                if (existing.Name != beacon.Name || existing.PrimaryIp != preferredIp ||
                    existing.LinkSpeedMbps != beacon.LinkSpeedMbps || existing.ControlPort != beacon.ControlPort)
                {
                    changed = true;
                    shouldSave = true;
                }

                existing.Name = string.IsNullOrEmpty(beacon.Name) ? preferredIp : beacon.Name;
                existing.PrimaryIp = preferredIp;
                existing.Ips = beacon.Ips ?? new List<string>();
                if (!string.IsNullOrEmpty(preferredIp) && !existing.Ips.Contains(preferredIp))
                {
                    existing.Ips.Insert(0, preferredIp);
                }
                existing.ControlPort = beacon.ControlPort > 0 ? beacon.ControlPort : 48720;
                existing.DataPort = beacon.DataPort > 0 ? beacon.DataPort : 48722;
                existing.LinkSpeedMbps = beacon.LinkSpeedMbps;
                existing.LinkType = string.IsNullOrEmpty(beacon.LinkType) ? "LAN" : beacon.LinkType;
                existing.Os = string.IsNullOrEmpty(beacon.Os) ? "Windows" : beacon.Os;
                existing.Version = string.IsNullOrEmpty(beacon.Version) ? "1.0" : beacon.Version;
                if (manual) existing.Manual = true;
                if (!string.IsNullOrEmpty(discoveryMode))
                {
                    if (discoveryMode == "lan") existing.LastUdpUnixMs = now;
                    // Prefer "lan" over "tcp" if UDP was received recently
                    if (discoveryMode == "lan" || (now - existing.LastUdpUnixMs) > 9000)
                    {
                        if (existing.DiscoveryMode != discoveryMode) changed = true;
                        existing.DiscoveryMode = discoveryMode;
                    }
                }
                existing.LastSeenUnixMs = now;
                existing.Online = true;
                result = ClonePeer(existing);

                long lastHello;
                if (!_lastHelloSentMs.TryGetValue(beacon.Id, out lastHello) || (now - lastHello) > 15000)
                {
                    shouldHello = true;
                    _lastHelloSentMs[beacon.Id] = now;
                }
            }

            if (shouldSave) SavePeers();
            if (changed && PeersChanged != null) PeersChanged();

            // Send TCP hello back so asymmetric UDP/VPN/Firewall peers still discover us automatically
            if (shouldHello && discoveryMode != "hello_reply")
            {
                SendHelloAsync(result.PrimaryIp, result.ControlPort);
            }
            return result;
        }

        private string PickBestPeerIp(List<string> ips, string sourceIp)
        {
            if (!string.IsNullOrEmpty(sourceIp) && !sourceIp.StartsWith("127."))
            {
                // Prefer source IP on a matching local subnet if available
                if (IsSameSubnetAsLocal(sourceIp)) return sourceIp;
            }
            if (ips != null)
            {
                for (int i = 0; i < ips.Count; i++)
                {
                    if (IsSameSubnetAsLocal(ips[i])) return ips[i];
                }
            }
            if (!string.IsNullOrEmpty(sourceIp)) return sourceIp;
            if (ips != null && ips.Count > 0) return ips[0];
            return "";
        }

        private bool IsSameSubnetAsLocal(string ipStr)
        {
            try
            {
                IPAddress target = IPAddress.Parse(ipStr);
                byte[] tb = target.GetAddressBytes();
                List<NetworkInterfaceSnapshot> nics = GetActiveInterfaces();
                for (int i = 0; i < nics.Count; i++)
                {
                    if (nics[i].Type == "Virtual") continue;
                    byte[] lb = IPAddress.Parse(nics[i].Ip).GetAddressBytes();
                    if (tb[0] == lb[0] && tb[1] == lb[1] && tb[2] == lb[2]) return true;
                }
            }
            catch { }
            return false;
        }

        public void RefreshPeerSeen(string peerId, string remoteIp)
        {
            long now = UnixNowMs();
            bool changed = false;
            lock (_peersLock)
            {
                foreach (PeerInfo p in _peers.Values)
                {
                    if ((!string.IsNullOrEmpty(peerId) && p.Id == peerId) ||
                        (!string.IsNullOrEmpty(remoteIp) && (p.PrimaryIp == remoteIp || p.Ips.Contains(remoteIp))))
                    {
                        p.LastSeenUnixMs = now;
                        if (!p.Online)
                        {
                            p.Online = true;
                            changed = true;
                        }
                    }
                }
            }
            if (changed && PeersChanged != null) PeersChanged();
        }

        private void PruneOrProbeStalePeers()
        {
            long now = UnixNowMs();
            bool changed = false;
            var toProbe = new List<PeerInfo>();

            lock (_peersLock)
            {
                var keys = new List<string>(_peers.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    PeerInfo p = _peers[keys[i]];
                    if (!p.Online) continue;

                    long age = now - p.LastSeenUnixMs;
                    if (age > 6000 && age <= 10500)
                    {
                        long lastProbe;
                        if (!_lastTcpProbeMs.TryGetValue(p.Id, out lastProbe) || (now - lastProbe) > 3500)
                        {
                            _lastTcpProbeMs[p.Id] = now;
                            toProbe.Add(ClonePeer(p));
                        }
                    }
                    else if (age > 10500)
                    {
                        p.Online = false;
                        changed = true;
                    }
                }
            }

            for (int i = 0; i < toProbe.Count; i++)
            {
                ProbePeerAsync(toProbe[i]);
            }

            if (changed && PeersChanged != null)
            {
                PeersChanged();
            }
        }

        public void ProbeKnownPeersAsync()
        {
            List<PeerInfo> snapshot = GetPeers();
            for (int i = 0; i < snapshot.Count; i++)
            {
                ProbePeerAsync(snapshot[i]);
            }
        }

        private void ProbeOfflinePeersAsync()
        {
            long now = UnixNowMs();
            var toProbe = new List<PeerInfo>();
            lock (_peersLock)
            {
                foreach (PeerInfo p in _peers.Values)
                {
                    if (p.Online) continue;
                    long lastProbe;
                    if (!_lastTcpProbeMs.TryGetValue(p.Id, out lastProbe) || (now - lastProbe) > 5000)
                    {
                        _lastTcpProbeMs[p.Id] = now;
                        toProbe.Add(ClonePeer(p));
                    }
                }
            }
            for (int i = 0; i < toProbe.Count; i++)
            {
                ProbePeerAsync(toProbe[i]);
            }
        }

        private void ProbePeerAsync(PeerInfo peer)
        {
            if (peer == null || string.IsNullOrEmpty(peer.PrimaryIp)) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    ProbePeerTcp(peer.PrimaryIp, peer.ControlPort, peer.Manual);
                }
                catch { }
            });
        }

        private void SendHelloAsync(string ip, int port)
        {
            if (string.IsNullOrEmpty(ip)) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string url = string.Format("http://{0}:{1}/peer/hello", ip, port > 0 ? port : 48720);
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Method = "POST";
                    req.ContentType = "application/json; charset=utf-8";
                    req.Timeout = 2000;
                    req.ReadWriteTimeout = 2000;
                    byte[] data = Encoding.UTF8.GetBytes(JsonHelper.Serialize(BuildLocalBeacon()));
                    req.ContentLength = data.Length;
                    using (Stream s = req.GetRequestStream()) { s.Write(data, 0, data.Length); }
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string body = sr.ReadToEnd();
                        DiscoveryBeacon remoteBeacon = JsonHelper.Deserialize<DiscoveryBeacon>(body);
                        if (remoteBeacon != null && !string.IsNullOrEmpty(remoteBeacon.Id) && remoteBeacon.Id != _settings.DeviceId)
                        {
                            UpsertPeerFromBeacon(remoteBeacon, ip, false, "hello_reply");
                        }
                    }
                }
                catch { }
            });
        }

        public void ScanArpNeighborsAsync()
        {
            if (_arpScanRunning || !_running) return;
            _arpScanRunning = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    List<NetworkInterfaceSnapshot> nics = GetActiveInterfaces();
                    var localIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var prefixes = new List<string>();
                    for (int i = 0; i < nics.Count; i++)
                    {
                        if (nics[i].Type == "Virtual") continue;
                        localIps.Add(nics[i].Ip);
                        int lastDot = nics[i].Ip.LastIndexOf('.');
                        if (lastDot > 0)
                        {
                            string pref = nics[i].Ip.Substring(0, lastDot + 1);
                            if (!prefixes.Contains(pref)) prefixes.Add(pref);
                        }
                    }
                    if (prefixes.Count == 0) return;

                    var psi = new ProcessStartInfo
                    {
                        FileName = "arp.exe",
                        Arguments = "-a",
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    string output = "";
                    using (Process p = Process.Start(psi))
                    {
                        if (p != null)
                        {
                            output = p.StandardOutput.ReadToEnd();
                            p.WaitForExit(2000);
                        }
                    }

                    var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    MatchCollection matches = Regex.Matches(output, @"\b(\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})\b");
                    for (int i = 0; i < matches.Count; i++)
                    {
                        string ip = matches[i].Groups[1].Value;
                        if (localIps.Contains(ip) || ip.EndsWith(".255") || ip.EndsWith(".1")) continue;
                        for (int pIdx = 0; pIdx < prefixes.Count; pIdx++)
                        {
                            if (ip.StartsWith(prefixes[pIdx]))
                            {
                                candidates.Add(ip);
                                break;
                            }
                        }
                    }

                    foreach (string cand in candidates)
                    {
                        string targetIp = cand;
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            try
                            {
                                // Fast TCP port check first (350ms) before HTTP GET
                                using (var tcp = new TcpClient())
                                {
                                    IAsyncResult ar = tcp.BeginConnect(targetIp, _settings.ControlPort, null, null);
                                    if (!ar.AsyncWaitHandle.WaitOne(350)) return;
                                    tcp.EndConnect(ar);
                                }
                                ProbePeerTcp(targetIp, _settings.ControlPort, false);
                            }
                            catch { }
                        });
                    }
                }
                catch { }
                finally
                {
                    _arpScanRunning = false;
                }
            });
        }

        private PeerInfo ProbePeerTcp(string ip, int port, bool manual)
        {
            string url = string.Format("http://{0}:{1}/peer/info", ip, port > 0 ? port : 48720);
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 1800;
            req.ReadWriteTimeout = 1800;

            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                string body = sr.ReadToEnd();
                DiscoveryBeacon beacon = JsonHelper.Deserialize<DiscoveryBeacon>(body);
                if (beacon == null || string.IsNullOrEmpty(beacon.Id) || beacon.Id == _settings.DeviceId) return null;
                return UpsertPeerFromBeacon(beacon, ip, manual, "tcp");
            }
        }

        public Dictionary<string, object> GetNetworkDiagnostics()
        {
            bool hasPublicProfile = false;
            var publicAdapters = new List<string>();
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -Command \"Get-NetConnectionProfile | Where-Object { $_.NetworkCategory -eq 'Public' } | Select-Object -ExpandProperty InterfaceAlias\"",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (Process p = Process.Start(psi))
                {
                    if (p != null)
                    {
                        string outStr = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(1500);
                        string[] lines = outStr.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        for (int i = 0; i < lines.Length; i++)
                        {
                            string alias = lines[i].Trim();
                            if (alias.Length > 0 && !alias.ToLowerInvariant().Contains("vethernet"))
                            {
                                hasPublicProfile = true;
                                publicAdapters.Add(alias);
                            }
                        }
                    }
                }
            }
            catch { }

            return new Dictionary<string, object>
            {
                { "hasPublicProfile", hasPublicProfile },
                { "publicAdapters", publicAdapters }
            };
        }

        public List<PeerInfo> GetPeers()
        {
            var list = new List<PeerInfo>();
            lock (_peersLock)
            {
                foreach (PeerInfo p in _peers.Values)
                {
                    list.Add(ClonePeer(p));
                }
            }
            list.Sort(delegate(PeerInfo a, PeerInfo b)
            {
                if (a.Online != b.Online) return b.Online.CompareTo(a.Online);
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        public PeerInfo GetPeer(string peerId)
        {
            if (string.IsNullOrEmpty(peerId)) return null;
            lock (_peersLock)
            {
                PeerInfo p;
                if (_peers.TryGetValue(peerId, out p)) return ClonePeer(p);
            }
            return null;
        }

        public PeerInfo ConnectManualIp(string ipOrHost, int port)
        {
            if (string.IsNullOrEmpty(ipOrHost)) throw new ArgumentException("IP address is required.");
            string cleanHost = ipOrHost.Trim();
            int targetPort = port > 0 ? port : 48720;

            string url = string.Format("http://{0}:{1}/peer/info", cleanHost, targetPort);
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 3500;
            req.ReadWriteTimeout = 3500;

            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                string body = sr.ReadToEnd();
                DiscoveryBeacon beacon = JsonHelper.Deserialize<DiscoveryBeacon>(body);
                if (beacon == null || string.IsNullOrEmpty(beacon.Id))
                {
                    throw new Exception("Device responded, but is not running LanBeam.");
                }
                if (beacon.Id == _settings.DeviceId)
                {
                    throw new Exception("That IP belongs to this PC.");
                }
                return UpsertPeerFromBeacon(beacon, cleanHost, true, "tcp");
            }
        }

        private void LoadSavedPeers()
        {
            if (string.IsNullOrEmpty(_peersFilePath) || !File.Exists(_peersFilePath)) return;
            try
            {
                string json = File.ReadAllText(_peersFilePath, Encoding.UTF8);
                List<SavedPeerEntry> saved = JsonHelper.Deserialize<List<SavedPeerEntry>>(json);
                if (saved == null) return;
                lock (_peersLock)
                {
                    for (int i = 0; i < saved.Count; i++)
                    {
                        SavedPeerEntry s = saved[i];
                        if (string.IsNullOrEmpty(s.Id) || s.Id == _settings.DeviceId || string.IsNullOrEmpty(s.PrimaryIp)) continue;
                        if (_peers.ContainsKey(s.Id)) continue;
                        _peers[s.Id] = new PeerInfo
                        {
                            Id = s.Id,
                            Name = string.IsNullOrEmpty(s.Name) ? s.PrimaryIp : s.Name,
                            PrimaryIp = s.PrimaryIp,
                            Ips = new List<string> { s.PrimaryIp },
                            ControlPort = s.ControlPort > 0 ? s.ControlPort : 48720,
                            DataPort = s.DataPort > 0 ? s.DataPort : 48722,
                            Manual = s.Manual,
                            DiscoveryMode = "tcp",
                            Online = false
                        };
                    }
                }
            }
            catch { }
        }

        private void SavePeers()
        {
            if (string.IsNullOrEmpty(_peersFilePath)) return;
            try
            {
                var list = new List<SavedPeerEntry>();
                lock (_peersLock)
                {
                    foreach (PeerInfo p in _peers.Values)
                    {
                        list.Add(new SavedPeerEntry
                        {
                            Id = p.Id,
                            Name = p.Name,
                            PrimaryIp = p.PrimaryIp,
                            ControlPort = p.ControlPort,
                            DataPort = p.DataPort,
                            Manual = p.Manual
                        });
                    }
                }
                string dir = Path.GetDirectoryName(_peersFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(_peersFilePath, JsonHelper.Serialize(list), Encoding.UTF8);
            }
            catch { }
        }

        private static PeerInfo ClonePeer(PeerInfo src)
        {
            return new PeerInfo
            {
                Id = src.Id,
                Name = src.Name,
                PrimaryIp = src.PrimaryIp,
                Ips = new List<string>(src.Ips),
                ControlPort = src.ControlPort,
                DataPort = src.DataPort,
                LinkSpeedMbps = src.LinkSpeedMbps,
                LinkType = src.LinkType,
                Os = src.Os,
                Version = src.Version,
                Manual = src.Manual,
                LastSeenUnixMs = src.LastSeenUnixMs,
                LastUdpUnixMs = src.LastUdpUnixMs,
                DiscoveryMode = src.DiscoveryMode,
                Online = src.Online
            };
        }

        public void Dispose()
        {
            _running = false;
            try { if (_rxClient != null) _rxClient.Close(); } catch { }
            try { if (_txClient != null) _txClient.Close(); } catch { }
        }
    }
}
