using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;

namespace LanBeam
{
    public interface IHostActions
    {
        void SaveSettings(AppSettings settings);
        string[] PickFiles();
        string PickFolder(string title, string initialPath);
        string GetClipboardText();
        void OpenInExplorer(string path, bool selectFile);
        bool AddFirewallRule(out string message);
        string GetExePath();
    }

    internal class PrefixedStream : Stream
    {
        private readonly Stream _inner;
        private readonly byte[] _prefix;
        private int _pos;

        public PrefixedStream(byte[] prefix, int offset, int count, Stream inner)
        {
            _prefix = prefix;
            _pos = offset;
            _end = offset + count;
            _inner = inner;
        }

        private readonly int _end;

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos < _end)
            {
                int avail = _end - _pos;
                int copy = Math.Min(avail, count);
                Buffer.BlockCopy(_prefix, _pos, buffer, offset, copy);
                _pos += copy;
                return copy;
            }
            return _inner.Read(buffer, offset, count);
        }
    }

    internal class SseClient
    {
        public TcpClient Client;
        public NetworkStream Stream;
        public readonly object WriteLock = new object();
    }

    public class ControlHttpServer : IDisposable
    {
        private readonly AppSettings _settings;
        private readonly NetworkDiscovery _discovery;
        private readonly TransferEngine _engine;
        private readonly IHostActions _host;
        private readonly string _sessionToken;
        private readonly string _uiOverrideDir;

        private readonly object _sseLock = new object();
        private readonly List<SseClient> _sseClients = new List<SseClient>();

        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;

        public string SessionToken { get { return _sessionToken; } }

        public ControlHttpServer(AppSettings settings, NetworkDiscovery discovery, TransferEngine engine, IHostActions host, string uiOverrideDir)
        {
            _settings = settings;
            _discovery = discovery;
            _engine = engine;
            _host = host;
            _uiOverrideDir = uiOverrideDir;
            _sessionToken = Guid.NewGuid().ToString("N");

            _discovery.PeersChanged += OnPeersChanged;
            _engine.StateEvent += OnEngineEvent;
        }

        public void Start()
        {
            if (_running) return;
            _running = true;

            _listener = new TcpListener(IPAddress.Any, _settings.ControlPort);
            _listener.Start(128);

            _acceptThread = new Thread(AcceptLoop);
            _acceptThread.IsBackground = true;
            _acceptThread.Name = "LanBeam-HttpAccept";
            _acceptThread.Start();
        }

        private void OnPeersChanged()
        {
            BroadcastSse("peers", _discovery.GetPeers());
        }

        private void OnEngineEvent(string eventType, object payload)
        {
            BroadcastSse(eventType, payload);
        }

        private void BroadcastSse(string eventName, object payload)
        {
            string line = string.Format("event: {0}\ndata: {1}\n\n", eventName, JsonHelper.Serialize(payload));
            byte[] bytes = Encoding.UTF8.GetBytes(line);

            List<SseClient> snapshot;
            lock (_sseLock)
            {
                if (_sseClients.Count == 0) return;
                snapshot = new List<SseClient>(_sseClients);
            }

            var dead = new List<SseClient>();
            for (int i = 0; i < snapshot.Count; i++)
            {
                SseClient c = snapshot[i];
                try
                {
                    lock (c.WriteLock)
                    {
                        c.Stream.Write(bytes, 0, bytes.Length);
                        c.Stream.Flush();
                    }
                }
                catch
                {
                    dead.Add(c);
                }
            }

            if (dead.Count > 0)
            {
                lock (_sseLock)
                {
                    for (int i = 0; i < dead.Count; i++)
                    {
                        _sseClients.Remove(dead[i]);
                        try { dead[i].Client.Close(); } catch { }
                    }
                }
            }
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient client = _listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(delegate(object s)
                    {
                        HandleConnection((TcpClient)s);
                    }, client);
                }
                catch (SocketException)
                {
                    if (!_running) break;
                    Thread.Sleep(50);
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(50);
                }
            }
        }

        private void HandleConnection(TcpClient client)
        {
            bool keepClientOpenForSse = false;
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 300000;
                client.SendTimeout = 60000;
                NetworkStream net = client.GetStream();

                var remoteEp = client.Client.RemoteEndPoint as IPEndPoint;
                IPAddress remoteIp = remoteEp != null ? remoteEp.Address : IPAddress.Loopback;
                bool isLoopback = IPAddress.IsLoopback(remoteIp);
                string remoteIpStr = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4().ToString() : remoteIp.ToString();

                byte[] headerBuf = new byte[65536];
                int totalRead = 0;
                int headerEnd = -1;

                while (totalRead < headerBuf.Length)
                {
                    int r = net.Read(headerBuf, totalRead, headerBuf.Length - totalRead);
                    if (r <= 0) return;
                    totalRead += r;
                    headerEnd = FindHeaderEnd(headerBuf, totalRead);
                    if (headerEnd >= 0) break;
                }

                if (headerEnd < 0)
                {
                    SendError(net, 431, "Headers too large");
                    return;
                }

                string headerText = Encoding.ASCII.GetString(headerBuf, 0, headerEnd);
                string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                if (lines.Length == 0) return;

                string[] reqLine = lines[0].Split(' ');
                if (reqLine.Length < 2) return;

                string method = reqLine[0].ToUpperInvariant();
                string rawTarget = reqLine[1];
                string path = rawTarget;
                string query = "";
                int qIdx = rawTarget.IndexOf('?');
                if (qIdx >= 0)
                {
                    path = rawTarget.Substring(0, qIdx);
                    query = rawTarget.Substring(qIdx + 1);
                }
                path = Uri.UnescapeDataString(path);

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon > 0)
                    {
                        string k = lines[i].Substring(0, colon).Trim();
                        string v = lines[i].Substring(colon + 1).Trim();
                        headers[k] = v;
                    }
                }

                int bodyStart = headerEnd + 4;
                int extraLen = totalRead - bodyStart;
                Stream bodyStream = new PrefixedStream(headerBuf, bodyStart, extraLen, net);

                long contentLength = 0;
                string clVal;
                if (headers.TryGetValue("Content-Length", out clVal))
                {
                    long.TryParse(clVal, out contentLength);
                }

                // SSE stream (loopback only)
                if (method == "GET" && path == "/api/events")
                {
                    if (!isLoopback) { SendError(net, 403, "Forbidden"); return; }
                    string sseHead = "HTTP/1.1 200 OK\r\n" +
                                     "Content-Type: text/event-stream; charset=utf-8\r\n" +
                                     "Cache-Control: no-cache\r\n" +
                                     "Connection: keep-alive\r\n\r\n";
                    byte[] hBytes = Encoding.ASCII.GetBytes(sseHead);
                    net.Write(hBytes, 0, hBytes.Length);
                    net.Flush();

                    var sseClient = new SseClient { Client = client, Stream = net };
                    lock (_sseLock) { _sseClients.Add(sseClient); }
                    keepClientOpenForSse = true;

                    // Send initial ping + snapshot
                    string initLine = string.Format("event: ready\ndata: {{\"ok\":true}}\n\n");
                    byte[] initBytes = Encoding.UTF8.GetBytes(initLine);
                    lock (sseClient.WriteLock)
                    {
                        net.Write(initBytes, 0, initBytes.Length);
                        net.Flush();
                    }
                    return;
                }

                // Static UI & Downloads
                if (method == "GET" && path == "/")
                {
                    if (isLoopback)
                    {
                        string html = LoadUiAsset("index.html");
                        html = html.Replace("__SESSION_TOKEN_PLACEHOLDER__", _sessionToken);
                        SendText(net, 200, "text/html; charset=utf-8", html);
                    }
                    else
                    {
                        if (!_settings.AllowWebGuest)
                        {
                            SendText(net, 403, "text/html; charset=utf-8", "<html><body style='font-family:sans-serif;padding:40px'><h2>LanBeam Web Share is disabled on this PC.</h2></body></html>");
                            return;
                        }
                        string guest = LoadUiAsset("guest.html");
                        SendText(net, 200, "text/html; charset=utf-8", guest);
                    }
                    return;
                }

                if (method == "GET" && (path == "/styles.css" || path == "/app.js"))
                {
                    string ct = path.EndsWith(".css") ? "text/css; charset=utf-8" : "application/javascript; charset=utf-8";
                    string asset = LoadUiAsset(path.TrimStart('/'));
                    if (asset == null) { SendError(net, 404, "Not found"); return; }
                    SendText(net, 200, ct, asset);
                    return;
                }

                if (method == "GET" && path == "/download/LanBeam.exe")
                {
                    string exePath = _host.GetExePath();
                    if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                    {
                        SendError(net, 404, "Executable not available");
                        return;
                    }
                    SendFileDownload(net, exePath, "LanBeam.exe");
                    return;
                }

                // LAN Peer endpoints (accessible from peers on switch / Wi-Fi)
                if (path.StartsWith("/peer/"))
                {
                    HandlePeerRoute(method, path, bodyStream, contentLength, remoteIpStr, net);
                    return;
                }

                // Web Guest endpoints (for devices without LanBeam.exe)
                if (path.StartsWith("/guest/"))
                {
                    if (!_settings.AllowWebGuest && !isLoopback)
                    {
                        SendJson(net, 403, new Dictionary<string, object> { { "ok", false }, { "error", "Web guest mode is disabled" } });
                        return;
                    }
                    HandleGuestRoute(method, path, query, bodyStream, contentLength, remoteIpStr, net);
                    return;
                }

                // Local UI API endpoints (Loopback ONLY + Session Token for POST)
                if (path.StartsWith("/api/"))
                {
                    if (!isLoopback)
                    {
                        DrainSmallBody(bodyStream, contentLength);
                        SendJson(net, 403, new Dictionary<string, object> { { "ok", false }, { "error", "Local API is restricted to localhost" } });
                        return;
                    }
                    if (method != "GET")
                    {
                        string tok;
                        headers.TryGetValue("X-LanBeam-Token", out tok);
                        if (tok != _sessionToken)
                        {
                            DrainSmallBody(bodyStream, contentLength);
                            SendJson(net, 403, new Dictionary<string, object> { { "ok", false }, { "error", "Invalid session token" } });
                            return;
                        }
                    }
                    HandleLocalApiRoute(method, path, query, bodyStream, contentLength, net);
                    return;
                }

                SendError(net, 404, "Not Found");
            }
            catch
            {
                // Ignore broken client sockets
            }
            finally
            {
                if (!keepClientOpenForSse)
                {
                    try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                    try { client.Close(); } catch { }
                }
            }
        }

        private void HandlePeerRoute(string method, string path, Stream bodyStream, long contentLength, string remoteIp, NetworkStream net)
        {
            if (method == "GET" && path == "/peer/info")
            {
                _discovery.RefreshPeerSeen(null, remoteIp);
                SendJson(net, 200, _discovery.BuildLocalBeacon());
                return;
            }

            if (method == "POST" && path == "/peer/hello")
            {
                Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                string json = JsonHelper.Serialize(body);
                DiscoveryBeacon remoteBeacon = JsonHelper.Deserialize<DiscoveryBeacon>(json);
                if (remoteBeacon != null && !string.IsNullOrEmpty(remoteBeacon.Id))
                {
                    _discovery.UpsertPeerFromBeacon(remoteBeacon, remoteIp, false, "hello_reply");
                }
                SendJson(net, 200, _discovery.BuildLocalBeacon());
                return;
            }

            if (method == "POST" && path == "/peer/chat")
            {
                Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                string senderId = body.ContainsKey("senderId") ? Convert.ToString(body["senderId"]) : remoteIp;
                _discovery.RefreshPeerSeen(senderId, remoteIp);
                string senderName = body.ContainsKey("senderName") ? Convert.ToString(body["senderName"]) : remoteIp;
                string channel = body.ContainsKey("channel") ? Convert.ToString(body["channel"]) : "direct";
                string text = body.ContainsKey("text") ? Convert.ToString(body["text"]) : "";

                var msg = new ChatMessage
                {
                    Id = body.ContainsKey("id") ? Convert.ToString(body["id"]) : Guid.NewGuid().ToString("N"),
                    PeerId = channel == "broadcast" ? "all" : senderId,
                    SenderId = senderId,
                    SenderName = senderName,
                    Channel = channel,
                    Text = text,
                    TimestampMs = body.ContainsKey("timestampMs") ? Convert.ToInt64(body["timestampMs"]) : NetworkDiscovery.UnixNowMs(),
                    Outgoing = false
                };
                _engine.AddIncomingChat(msg);
                SendJson(net, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            if (method == "POST" && path == "/peer/transfer/offer")
            {
                Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                string senderId = body.ContainsKey("senderId") ? Convert.ToString(body["senderId"]) : "";
                _discovery.RefreshPeerSeen(senderId, remoteIp);
                string status = _engine.HandleIncomingOffer(body, remoteIp);
                SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "status", status } });
                return;
            }

            if (method == "POST" && path == "/peer/transfer/decision")
            {
                _discovery.RefreshPeerSeen(null, remoteIp);
                Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                string id = Convert.ToString(body["transferId"]);
                bool accepted = body.ContainsKey("accepted") && Convert.ToBoolean(body["accepted"]);
                string reason = body.ContainsKey("reason") ? Convert.ToString(body["reason"]) : "";
                _engine.HandlePeerDecision(id, accepted, reason);
                SendJson(net, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            if (method == "POST" && path == "/peer/transfer/complete")
            {
                _discovery.RefreshPeerSeen(null, remoteIp);
                Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                string id = Convert.ToString(body["transferId"]);
                ArrayList checksums = body.ContainsKey("checksums") ? body["checksums"] as ArrayList : null;
                _engine.HandleIncomingComplete(id, checksums);
                SendJson(net, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            if (method == "POST" && path == "/peer/transfer/cancel")
            {
                Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                string id = Convert.ToString(body["transferId"]);
                _engine.CancelTransfer(id, false);
                SendJson(net, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            SendError(net, 404, "Unknown peer endpoint");
        }

        private void HandleGuestRoute(string method, string path, string query, Stream bodyStream, long contentLength, string remoteIp, NetworkStream net)
        {
            if (method == "GET" && path == "/guest/info")
            {
                DiscoveryBeacon b = _discovery.BuildLocalBeacon();
                SendJson(net, 200, new Dictionary<string, object>
                {
                    { "ok", true },
                    { "name", b.Name },
                    { "ips", b.Ips },
                    { "linkSpeedMbps", b.LinkSpeedMbps },
                    { "linkType", b.LinkType },
                    { "hasExe", !string.IsNullOrEmpty(_host.GetExePath()) && File.Exists(_host.GetExePath()) }
                });
                return;
            }

            if (method == "POST" && path == "/guest/chat")
            {
                Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                string senderName = body.ContainsKey("name") ? Convert.ToString(body["name"]) : ("Guest (" + remoteIp + ")");
                string text = body.ContainsKey("text") ? Convert.ToString(body["text"]) : "";
                var msg = new ChatMessage
                {
                    Id = Guid.NewGuid().ToString("N"),
                    PeerId = "all",
                    SenderId = "guest-" + remoteIp,
                    SenderName = senderName,
                    Channel = "broadcast",
                    Text = text,
                    TimestampMs = NetworkDiscovery.UnixNowMs(),
                    Outgoing = false
                };
                _engine.AddIncomingChat(msg);
                SendJson(net, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            if (method == "POST" && path == "/guest/upload")
            {
                Dictionary<string, string> qs = ParseQuery(query);
                string rawName = qs.ContainsKey("filename") ? qs["filename"] : "guest_upload.bin";
                string safeName = PathSafety.SanitizeRelativePath(Path.GetFileName(rawName));
                Directory.CreateDirectory(_settings.DownloadDir);
                string destPath = PathSafety.GetUniqueFilePath(Path.Combine(_settings.DownloadDir, safeName));

                StreamBodyToFile(bodyStream, contentLength, destPath);
                long size = new FileInfo(destPath).Length;

                // Record chat notification so user sees the guest upload immediately
                _engine.AddIncomingChat(new ChatMessage
                {
                    Id = Guid.NewGuid().ToString("N"),
                    PeerId = "all",
                    SenderId = "guest-" + remoteIp,
                    SenderName = "Web Guest (" + remoteIp + ")",
                    Channel = "broadcast",
                    Text = string.Format("Uploaded file via Web Guest: {0} ({1})", Path.GetFileName(destPath), FormatBytes(size)),
                    TimestampMs = NetworkDiscovery.UnixNowMs(),
                    Outgoing = false
                });

                SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "savedAs", Path.GetFileName(destPath) }, { "bytes", size } });
                return;
            }

            SendError(net, 404, "Unknown guest endpoint");
        }

        private void HandleLocalApiRoute(string method, string path, string query, Stream bodyStream, long contentLength, NetworkStream net)
        {
            try
            {
                if (method == "GET" && path == "/api/state")
                {
                    SendJson(net, 200, new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "self", _discovery.BuildLocalBeacon() },
                        { "interfaces", _discovery.GetActiveInterfaces() },
                        { "peers", _discovery.GetPeers() },
                        { "transfers", _engine.GetTransfers() },
                        { "messages", _engine.GetMessages() },
                        { "settings", _settings }
                    });
                    return;
                }

                if (method == "POST" && path == "/api/settings")
                {
                    Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                    if (body.ContainsKey("deviceName"))
                    {
                        string dn = Convert.ToString(body["deviceName"]).Trim();
                        if (dn.Length > 0) _settings.DeviceName = dn;
                    }
                    if (body.ContainsKey("downloadDir"))
                    {
                        string dd = Convert.ToString(body["downloadDir"]).Trim();
                        if (dd.Length > 0) _settings.DownloadDir = dd;
                    }
                    if (body.ContainsKey("parallelStreams"))
                    {
                        int ps = Convert.ToInt32(body["parallelStreams"]);
                        _settings.ParallelStreams = Math.Max(1, Math.Min(8, ps));
                    }
                    if (body.ContainsKey("autoAccept")) _settings.AutoAccept = Convert.ToBoolean(body["autoAccept"]);
                    if (body.ContainsKey("verifySha256")) _settings.VerifySha256 = Convert.ToBoolean(body["verifySha256"]);
                    if (body.ContainsKey("allowWebGuest")) _settings.AllowWebGuest = Convert.ToBoolean(body["allowWebGuest"]);

                    _host.SaveSettings(_settings);
                    _discovery.BroadcastNow();
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "settings", _settings } });
                    return;
                }

                if (method == "POST" && path == "/api/pick-files")
                {
                    string[] files = _host.PickFiles();
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "cancelled", files == null || files.Length == 0 }, { "paths", files ?? new string[0] } });
                    return;
                }

                if (method == "POST" && path == "/api/pick-folder")
                {
                    string folder = _host.PickFolder("Select Folder to Send", "");
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "cancelled", string.IsNullOrEmpty(folder) }, { "path", folder ?? "" } });
                    return;
                }

                if (method == "POST" && path == "/api/pick-save-dir")
                {
                    string folder = _host.PickFolder("Select Folder for Received Files", _settings.DownloadDir);
                    if (!string.IsNullOrEmpty(folder))
                    {
                        _settings.DownloadDir = folder;
                        _host.SaveSettings(_settings);
                    }
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "cancelled", string.IsNullOrEmpty(folder) }, { "downloadDir", _settings.DownloadDir } });
                    return;
                }

                if (method == "POST" && path == "/api/send")
                {
                    Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                    string peerId = Convert.ToString(body["peerId"]);
                    var rawPaths = body["paths"] as ArrayList;
                    var paths = new List<string>();
                    if (rawPaths != null)
                    {
                        for (int i = 0; i < rawPaths.Count; i++) paths.Add(Convert.ToString(rawPaths[i]));
                    }
                    TransferJob job = _engine.StartSendPaths(peerId, paths);
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "job", job } });
                    return;
                }

                if (method == "POST" && path == "/api/send-upload")
                {
                    Dictionary<string, string> qs = ParseQuery(query);
                    string peerId = qs.ContainsKey("peerId") ? qs["peerId"] : "";
                    string relName = qs.ContainsKey("filename") ? qs["filename"] : "file.bin";
                    string safeRel = PathSafety.SanitizeRelativePath(relName);

                    string tempDir = Path.Combine(Path.GetTempPath(), "LanBeamUploads");
                    Directory.CreateDirectory(tempDir);
                    string tempPath = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".part");
                    StreamBodyToFile(bodyStream, contentLength, tempPath);

                    long size = new FileInfo(tempPath).Length;
                    var items = new List<TransferFileItem>
                    {
                        new TransferFileItem { Index = 0, RelativePath = safeRel, LocalPath = tempPath, Size = size }
                    };
                    TransferJob job = _engine.StartSendTempFiles(peerId, items);
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "job", job } });
                    return;
                }

                if (method == "POST" && path == "/api/transfer/accept")
                {
                    Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                    TransferJob job = _engine.AcceptIncomingTransfer(Convert.ToString(body["transferId"]));
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "job", job } });
                    return;
                }

                if (method == "POST" && path == "/api/transfer/decline")
                {
                    Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                    TransferJob job = _engine.DeclineIncomingTransfer(Convert.ToString(body["transferId"]));
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "job", job } });
                    return;
                }

                if (method == "POST" && path == "/api/transfer/cancel")
                {
                    Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                    TransferJob job = _engine.CancelTransfer(Convert.ToString(body["transferId"]), true);
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "job", job } });
                    return;
                }

                if (method == "POST" && path == "/api/chat/send")
                {
                    Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                    string peerId = body.ContainsKey("peerId") ? Convert.ToString(body["peerId"]) : "";
                    string channel = body.ContainsKey("channel") ? Convert.ToString(body["channel"]) : "direct";
                    string text = body.ContainsKey("text") ? Convert.ToString(body["text"]) : "";
                    List<ChatMessage> sent = _engine.SendChat(peerId, channel, text);
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "messages", sent } });
                    return;
                }

                if (method == "POST" && path == "/api/chat/clipboard")
                {
                    Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                    string peerId = body.ContainsKey("peerId") ? Convert.ToString(body["peerId"]) : "";
                    string channel = body.ContainsKey("channel") ? Convert.ToString(body["channel"]) : "direct";
                    string clip = _host.GetClipboardText();
                    if (string.IsNullOrEmpty(clip))
                    {
                        SendJson(net, 400, new Dictionary<string, object> { { "ok", false }, { "error", "Clipboard has no text." } });
                        return;
                    }
                    List<ChatMessage> sent = _engine.SendChat(peerId, channel, clip);
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "messages", sent } });
                    return;
                }

                if (method == "POST" && path == "/api/peer/connect")
                {
                    Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                    string ip = body.ContainsKey("ip") ? Convert.ToString(body["ip"]) : "";
                    int port = body.ContainsKey("port") ? Convert.ToInt32(body["port"]) : _settings.ControlPort;
                    PeerInfo peer = _discovery.ConnectManualIp(ip, port);
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true }, { "peer", peer } });
                    return;
                }

                if (method == "GET" && path == "/api/diagnostics")
                {
                    SendJson(net, 200, new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "diagnostics", _discovery.GetNetworkDiagnostics() }
                    });
                    return;
                }

                if (method == "POST" && path == "/api/peer/refresh")
                {
                    _discovery.BroadcastNow();
                    _discovery.ProbeKnownPeersAsync();
                    _discovery.ScanArpNeighborsAsync();
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (method == "POST" && path == "/api/open-folder")
                {
                    Dictionary<string, object> body = ReadJsonBody(bodyStream, contentLength);
                    string p = body.ContainsKey("path") ? Convert.ToString(body["path"]) : _settings.DownloadDir;
                    bool sel = body.ContainsKey("select") && Convert.ToBoolean(body["select"]);
                    _host.OpenInExplorer(string.IsNullOrEmpty(p) ? _settings.DownloadDir : p, sel);
                    SendJson(net, 200, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (method == "POST" && path == "/api/firewall")
                {
                    string msg;
                    bool ok = _host.AddFirewallRule(out msg);
                    SendJson(net, ok ? 200 : 500, new Dictionary<string, object> { { "ok", ok }, { "message", msg } });
                    return;
                }

                SendJson(net, 404, new Dictionary<string, object> { { "ok", false }, { "error", "Unknown API endpoint" } });
            }
            catch (Exception ex)
            {
                SendJson(net, 400, new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } });
            }
        }

        private string LoadUiAsset(string fileName)
        {
            if (!string.IsNullOrEmpty(_uiOverrideDir))
            {
                string diskPath = Path.Combine(_uiOverrideDir, fileName);
                if (File.Exists(diskPath)) return File.ReadAllText(diskPath, Encoding.UTF8);
            }

            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream s = asm.GetManifestResourceStream(fileName))
            {
                if (s != null)
                {
                    using (var sr = new StreamReader(s, Encoding.UTF8))
                    {
                        return sr.ReadToEnd();
                    }
                }
            }
            return null;
        }

        private static int FindHeaderEnd(byte[] buf, int len)
        {
            for (int i = 0; i <= len - 4; i++)
            {
                if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                {
                    return i;
                }
            }
            return -1;
        }

        private static void DrainSmallBody(Stream s, long contentLength)
        {
            if (contentLength <= 0 || contentLength > 65536) return;
            byte[] discard = new byte[4096];
            long rem = contentLength;
            try
            {
                while (rem > 0)
                {
                    int r = s.Read(discard, 0, (int)Math.Min(discard.Length, rem));
                    if (r <= 0) break;
                    rem -= r;
                }
            }
            catch { }
        }

        private static Dictionary<string, object> ReadJsonBody(Stream s, long contentLength)
        {
            if (contentLength <= 0) return new Dictionary<string, object>();
            if (contentLength > 16 * 1024 * 1024) throw new InvalidOperationException("JSON body too large.");
            byte[] buf = new byte[(int)contentLength];
            int total = 0;
            while (total < buf.Length)
            {
                int r = s.Read(buf, total, buf.Length - total);
                if (r <= 0) break;
                total += r;
            }
            string json = Encoding.UTF8.GetString(buf, 0, total);
            return JsonHelper.DeserializeDict(json);
        }

        private static void StreamBodyToFile(Stream s, long contentLength, string destPath)
        {
            byte[] buf = new byte[1024 * 1024];
            long remaining = contentLength;
            using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024))
            {
                while (remaining > 0)
                {
                    int toRead = remaining > buf.Length ? buf.Length : (int)remaining;
                    int r = s.Read(buf, 0, toRead);
                    if (r <= 0) throw new EndOfStreamException("Upload interrupted.");
                    fs.Write(buf, 0, r);
                    remaining -= r;
                }
            }
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query)) return dict;
            string[] pairs = query.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                int eq = pairs[i].IndexOf('=');
                if (eq > 0)
                {
                    string k = Uri.UnescapeDataString(pairs[i].Substring(0, eq).Replace('+', ' '));
                    string v = Uri.UnescapeDataString(pairs[i].Substring(eq + 1).Replace('+', ' '));
                    dict[k] = v;
                }
            }
            return dict;
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return kb.ToString("0.0") + " KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return mb.ToString("0.0") + " MB";
            return (mb / 1024.0).ToString("0.00") + " GB";
        }

        private static void SendJson(NetworkStream net, int code, object obj)
        {
            SendText(net, code, "application/json; charset=utf-8", JsonHelper.Serialize(obj));
        }

        private static void SendError(NetworkStream net, int code, string msg)
        {
            SendText(net, code, "text/plain; charset=utf-8", msg);
        }

        private static void SendText(NetworkStream net, int code, string contentType, string body)
        {
            byte[] payload = Encoding.UTF8.GetBytes(body ?? "");
            string status = code == 200 ? "OK" : code == 400 ? "Bad Request" : code == 403 ? "Forbidden" : code == 404 ? "Not Found" : "Error";
            string head = string.Format(
                "HTTP/1.1 {0} {1}\r\nContent-Type: {2}\r\nContent-Length: {3}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n",
                code, status, contentType, payload.Length);
            byte[] hBytes = Encoding.ASCII.GetBytes(head);
            net.Write(hBytes, 0, hBytes.Length);
            if (payload.Length > 0) net.Write(payload, 0, payload.Length);
            net.Flush();
        }

        private static void SendFileDownload(NetworkStream net, string filePath, string downloadName)
        {
            var fi = new FileInfo(filePath);
            string head = string.Format(
                "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"{0}\"\r\nContent-Length: {1}\r\nConnection: close\r\n\r\n",
                downloadName, fi.Length);
            byte[] hBytes = Encoding.ASCII.GetBytes(head);
            net.Write(hBytes, 0, hBytes.Length);

            byte[] buf = new byte[256 * 1024];
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                int r;
                while ((r = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    net.Write(buf, 0, r);
                }
            }
            net.Flush();
        }

        public void Dispose()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
            lock (_sseLock)
            {
                for (int i = 0; i < _sseClients.Count; i++)
                {
                    try { _sseClients[i].Client.Close(); } catch { }
                }
                _sseClients.Clear();
            }
        }
    }
}
