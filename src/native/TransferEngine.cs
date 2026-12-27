using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace LanBeam
{
    public class TransferRuntimeState
    {
        public TransferJob Job;
        public long BytesTransferred;
        public long LastSampleBytes;
        public long LastSampleTickMs;
        public readonly object SyncRoot = new object();
        public readonly ManualResetEvent DecisionEvent = new ManualResetEvent(false);
        public bool AcceptedByPeer;
        public string DeclineReason;
    }

    public class TransferEngine : IDisposable
    {
        private const int BufferBytes = 2 * 1024 * 1024; // 2 MB I/O buffer per stream
        private const int SocketBufferBytes = 4 * 1024 * 1024; // 4 MB TCP window/socket buffer
        private const long ChunkSliceBytes = 8 * 1024 * 1024; // 8 MB stripe size for parallel load balancing
        private const byte FrameTypeChunk = 1;
        private const byte FrameTypeDone = 2;

        private readonly AppSettings _settings;
        private readonly NetworkDiscovery _discovery;
        private readonly object _jobsLock = new object();
        private readonly Dictionary<string, TransferRuntimeState> _states = new Dictionary<string, TransferRuntimeState>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _jobOrder = new List<string>();
        private readonly object _chatLock = new object();
        private readonly List<ChatMessage> _messages = new List<ChatMessage>();

        private TcpListener _dataListener;
        private Thread _acceptThread;
        private Thread _telemetryThread;
        private volatile bool _running;

        public event Action<string, object> StateEvent;

        public TransferEngine(AppSettings settings, NetworkDiscovery discovery)
        {
            _settings = settings;
            _discovery = discovery;
        }

        public void Start()
        {
            if (_running) return;
            _running = true;

            _dataListener = new TcpListener(IPAddress.Any, _settings.DataPort);
            _dataListener.Server.ReceiveBufferSize = SocketBufferBytes;
            _dataListener.Start(64);

            _acceptThread = new Thread(AcceptDataLoop);
            _acceptThread.IsBackground = true;
            _acceptThread.Name = "LanBeam-DataAccept";
            _acceptThread.Start();

            _telemetryThread = new Thread(TelemetryLoop);
            _telemetryThread.IsBackground = true;
            _telemetryThread.Name = "LanBeam-Telemetry";
            _telemetryThread.Start();
        }

        private void Emit(string eventType, object payload)
        {
            var handler = StateEvent;
            if (handler != null)
            {
                try { handler(eventType, payload); } catch { }
            }
        }

        private void AcceptDataLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient client = _dataListener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(delegate(object state)
                    {
                        HandleIncomingDataStream((TcpClient)state);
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

        private void HandleIncomingDataStream(TcpClient client)
        {
            byte[] header = new byte[64];
            byte[] ioBuf = new byte[BufferBytes];
            var openFiles = new Dictionary<int, FileStream>();
            TransferRuntimeState runtime = null;

            try
            {
                client.NoDelay = true;
                client.ReceiveBufferSize = SocketBufferBytes;
                client.SendBufferSize = 65536;
                client.ReceiveTimeout = 60000;
                client.SendTimeout = 30000;

                NetworkStream net = client.GetStream();

                while (_running)
                {
                    if (!ReadExact(net, header, 0, 64)) break;

                    if (header[0] != (byte)'L' || header[1] != (byte)'N' || header[2] != (byte)'B' || header[3] != (byte)'M')
                    {
                        throw new InvalidDataException("Invalid LanBeam stream magic.");
                    }

                    byte frameType = header[5];
                    string transferId = Encoding.ASCII.GetString(header, 6, 32);

                    if (runtime == null)
                    {
                        lock (_jobsLock)
                        {
                            _states.TryGetValue(transferId, out runtime);
                        }
                        if (runtime == null)
                        {
                            throw new InvalidOperationException("Unknown transfer ID: " + transferId);
                        }
                    }

                    if (frameType == FrameTypeDone)
                    {
                        foreach (FileStream fs in openFiles.Values)
                        {
                            try { fs.Flush(false); fs.Dispose(); } catch { }
                        }
                        openFiles.Clear();
                        net.WriteByte(0x06);
                        net.Flush();
                        break;
                    }

                    if (frameType != FrameTypeChunk)
                    {
                        throw new InvalidDataException("Unsupported frame type: " + frameType);
                    }

                    if (runtime.Job.CancelRequested || runtime.Job.Status == "cancelled" || runtime.Job.Status == "declined")
                    {
                        throw new OperationCanceledException("Transfer cancelled.");
                    }

                    int fileIndex = BitConverter.ToInt32(header, 38);
                    long offset = BitConverter.ToInt64(header, 42);
                    long length = BitConverter.ToInt64(header, 50);

                    if (fileIndex < 0 || fileIndex >= runtime.Job.Files.Count)
                    {
                        throw new IndexOutOfRangeException("Invalid file index.");
                    }

                    TransferFileItem fileItem = runtime.Job.Files[fileIndex];
                    FileStream targetStream;
                    if (!openFiles.TryGetValue(fileIndex, out targetStream))
                    {
                        targetStream = new FileStream(
                            fileItem.LocalPath,
                            FileMode.OpenOrCreate,
                            FileAccess.Write,
                            FileShare.ReadWrite,
                            BufferBytes,
                            FileOptions.None
                        );
                        openFiles[fileIndex] = targetStream;
                    }

                    if (targetStream.Position != offset)
                    {
                        targetStream.Seek(offset, SeekOrigin.Begin);
                    }

                    long remaining = length;
                    while (remaining > 0)
                    {
                        if (runtime.Job.CancelRequested) throw new OperationCanceledException("Cancelled.");
                        int toRead = remaining > ioBuf.Length ? ioBuf.Length : (int)remaining;
                        int read = net.Read(ioBuf, 0, toRead);
                        if (read <= 0) throw new EndOfStreamException("Unexpected end of TCP stream.");
                        targetStream.Write(ioBuf, 0, read);
                        remaining -= read;
                        Interlocked.Add(ref runtime.BytesTransferred, read);
                        lock (fileItem)
                        {
                            fileItem.BytesTransferred += read;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (runtime != null && !runtime.Job.CancelRequested &&
                    runtime.Job.Status != "completed" && runtime.Job.Status != "cancelled")
                {
                    FailJob(runtime, ex.Message);
                }
            }
            finally
            {
                foreach (FileStream fs in openFiles.Values)
                {
                    try { fs.Dispose(); } catch { }
                }
                try { client.Close(); } catch { }
            }
        }

        private static bool ReadExact(Stream s, byte[] buf, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int r = s.Read(buf, offset + total, count - total);
                if (r == 0)
                {
                    if (total == 0) return false;
                    throw new EndOfStreamException("Partial frame header.");
                }
                total += r;
            }
            return true;
        }

        private static void WriteFrameHeader(byte[] header, byte frameType, string transferId, int fileIndex, long offset, long length)
        {
            Array.Clear(header, 0, 64);
            header[0] = (byte)'L';
            header[1] = (byte)'N';
            header[2] = (byte)'B';
            header[3] = (byte)'M';
            header[4] = 1;
            header[5] = frameType;
            byte[] idBytes = Encoding.ASCII.GetBytes(transferId.PadRight(32, '0').Substring(0, 32));
            Buffer.BlockCopy(idBytes, 0, header, 6, 32);
            Buffer.BlockCopy(BitConverter.GetBytes(fileIndex), 0, header, 38, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(offset), 0, header, 42, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(length), 0, header, 50, 8);
        }

        public List<TransferJob> GetTransfers()
        {
            var list = new List<TransferJob>();
            lock (_jobsLock)
            {
                for (int i = _jobOrder.Count - 1; i >= 0; i--)
                {
                    TransferRuntimeState st;
                    if (_states.TryGetValue(_jobOrder[i], out st))
                    {
                        list.Add(CloneJob(st));
                    }
                }
            }
            return list;
        }

        public List<ChatMessage> GetMessages()
        {
            lock (_chatLock)
            {
                return new List<ChatMessage>(_messages);
            }
        }

        public ChatMessage AddIncomingChat(ChatMessage msg)
        {
            if (msg == null || string.IsNullOrEmpty(msg.Text)) return null;
            if (string.IsNullOrEmpty(msg.Id)) msg.Id = Guid.NewGuid().ToString("N");
            if (msg.TimestampMs <= 0) msg.TimestampMs = NetworkDiscovery.UnixNowMs();
            msg.Outgoing = false;

            lock (_chatLock)
            {
                _messages.Add(msg);
                if (_messages.Count > 500) _messages.RemoveAt(0);
            }
            Emit("chat", msg);
            return msg;
        }

        public List<ChatMessage> SendChat(string peerId, string channel, string text)
        {
            if (string.IsNullOrEmpty(text)) throw new ArgumentException("Message cannot be empty.");
            string trimmed = text.Trim();
            if (trimmed.Length == 0) throw new ArgumentException("Message cannot be empty.");

            var sent = new List<ChatMessage>();
            long now = NetworkDiscovery.UnixNowMs();

            if (channel == "broadcast" || string.IsNullOrEmpty(peerId))
            {
                var localMsg = new ChatMessage
                {
                    Id = Guid.NewGuid().ToString("N"),
                    PeerId = "all",
                    SenderId = _settings.DeviceId,
                    SenderName = _settings.DeviceName,
                    Channel = "broadcast",
                    Text = trimmed,
                    TimestampMs = now,
                    Outgoing = true
                };
                lock (_chatLock)
                {
                    _messages.Add(localMsg);
                    if (_messages.Count > 500) _messages.RemoveAt(0);
                }
                Emit("chat", localMsg);
                sent.Add(localMsg);

                List<PeerInfo> peers = _discovery.GetPeers();
                for (int i = 0; i < peers.Count; i++)
                {
                    if (!peers[i].Online) continue;
                    PeerInfo target = peers[i];
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            PostPeerJson(target.PrimaryIp, target.ControlPort, "/peer/chat", new Dictionary<string, object>
                            {
                                { "id", localMsg.Id },
                                { "senderId", _settings.DeviceId },
                                { "senderName", _settings.DeviceName },
                                { "channel", "broadcast" },
                                { "text", trimmed },
                                { "timestampMs", now }
                            });
                        }
                        catch { }
                    });
                }
            }
            else
            {
                PeerInfo peer = _discovery.GetPeer(peerId);
                if (peer == null) throw new Exception("Peer not found.");

                var localMsg = new ChatMessage
                {
                    Id = Guid.NewGuid().ToString("N"),
                    PeerId = peer.Id,
                    SenderId = _settings.DeviceId,
                    SenderName = _settings.DeviceName,
                    Channel = "direct",
                    Text = trimmed,
                    TimestampMs = now,
                    Outgoing = true
                };

                PostPeerJson(peer.PrimaryIp, peer.ControlPort, "/peer/chat", new Dictionary<string, object>
                {
                    { "id", localMsg.Id },
                    { "senderId", _settings.DeviceId },
                    { "senderName", _settings.DeviceName },
                    { "channel", "direct" },
                    { "text", trimmed },
                    { "timestampMs", now }
                });

                lock (_chatLock)
                {
                    _messages.Add(localMsg);
                    if (_messages.Count > 500) _messages.RemoveAt(0);
                }
                Emit("chat", localMsg);
                sent.Add(localMsg);
            }

            return sent;
        }

        public TransferJob StartSendPaths(string peerId, List<string> paths)
        {
            PeerInfo peer = _discovery.GetPeer(peerId);
            if (peer == null) throw new Exception("Selected PC is not connected.");
            if (paths == null || paths.Count == 0) throw new ArgumentException("No files or folders selected.");

            var items = new List<TransferFileItem>();
            long totalBytes = 0;
            int idx = 0;

            for (int i = 0; i < paths.Count; i++)
            {
                string raw = paths[i];
                if (string.IsNullOrEmpty(raw)) continue;
                if (File.Exists(raw))
                {
                    var fi = new FileInfo(raw);
                    items.Add(new TransferFileItem
                    {
                        Index = idx++,
                        RelativePath = fi.Name,
                        LocalPath = fi.FullName,
                        Size = fi.Length
                    });
                    totalBytes += fi.Length;
                }
                else if (Directory.Exists(raw))
                {
                    var rootDi = new DirectoryInfo(raw);
                    string baseDir = rootDi.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string rootFolderName = rootDi.Name;
                    string[] subFiles = Directory.GetFiles(baseDir, "*", SearchOption.AllDirectories);
                    for (int f = 0; f < subFiles.Length; f++)
                    {
                        var fi = new FileInfo(subFiles[f]);
                        string fullFile = fi.FullName;
                        string tail = fullFile.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase)
                            ? fullFile.Substring(baseDir.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                            : fi.Name;
                        string rel = rootFolderName + Path.DirectorySeparatorChar + tail;
                        items.Add(new TransferFileItem
                        {
                            Index = idx++,
                            RelativePath = rel,
                            LocalPath = fi.FullName,
                            Size = fi.Length
                        });
                        totalBytes += fi.Length;
                    }
                }
            }

            if (items.Count == 0) throw new Exception("Selected path contains no files.");
            return LaunchSendJob(peer, items, totalBytes, false);
        }

        public TransferJob StartSendTempFiles(string peerId, List<TransferFileItem> tempItems)
        {
            PeerInfo peer = _discovery.GetPeer(peerId);
            if (peer == null) throw new Exception("Selected PC is not connected.");
            if (tempItems == null || tempItems.Count == 0) throw new ArgumentException("No files provided.");

            long total = 0;
            for (int i = 0; i < tempItems.Count; i++)
            {
                tempItems[i].Index = i;
                total += tempItems[i].Size;
            }
            return LaunchSendJob(peer, tempItems, total, true);
        }

        private TransferJob LaunchSendJob(PeerInfo peer, List<TransferFileItem> items, long totalBytes, bool deleteTempAfter)
        {
            int streams = _settings.ParallelStreams;
            if (streams < 1) streams = 1;
            if (streams > 8) streams = 8;
            if (totalBytes < 4 * 1024 * 1024 && items.Count < 4) streams = 1;

            var job = new TransferJob
            {
                Id = Guid.NewGuid().ToString("N"),
                Direction = "send",
                PeerId = peer.Id,
                PeerName = peer.Name,
                PeerIp = peer.PrimaryIp,
                PeerControlPort = peer.ControlPort,
                PeerDataPort = peer.DataPort,
                Status = "waiting_peer",
                Streams = streams,
                TotalBytes = totalBytes,
                CreatedAtMs = NetworkDiscovery.UnixNowMs(),
                VerifySha256 = _settings.VerifySha256,
                Files = items
            };

            var runtime = new TransferRuntimeState { Job = job };
            lock (_jobsLock)
            {
                _states[job.Id] = runtime;
                _jobOrder.Add(job.Id);
            }
            Emit("transfer", CloneJob(runtime));

            Thread worker = new Thread(delegate()
            {
                ExecuteSendJob(runtime, deleteTempAfter);
            });
            worker.IsBackground = true;
            worker.Name = "LanBeam-Send-" + job.Id.Substring(0, 6);
            worker.Start();

            return CloneJob(runtime);
        }

        private void ExecuteSendJob(TransferRuntimeState runtime, bool deleteTempAfter)
        {
            TransferJob job = runtime.Job;
            try
            {
                var offerFiles = new List<Dictionary<string, object>>();
                for (int i = 0; i < job.Files.Count; i++)
                {
                    offerFiles.Add(new Dictionary<string, object>
                    {
                        { "index", job.Files[i].Index },
                        { "relativePath", job.Files[i].RelativePath.Replace('\\', '/') },
                        { "size", job.Files[i].Size }
                    });
                }

                var offerBody = new Dictionary<string, object>
                {
                    { "transferId", job.Id },
                    { "senderId", _settings.DeviceId },
                    { "senderName", _settings.DeviceName },
                    { "senderControlPort", _settings.ControlPort },
                    { "streams", job.Streams },
                    { "totalBytes", job.TotalBytes },
                    { "verifySha256", job.VerifySha256 },
                    { "files", offerFiles }
                };

                string offerRespJson = PostPeerJson(job.PeerIp, job.PeerControlPort, "/peer/transfer/offer", offerBody);
                Dictionary<string, object> offerResp = JsonHelper.DeserializeDict(offerRespJson);
                string initialStatus = offerResp.ContainsKey("status") ? Convert.ToString(offerResp["status"]) : "pending_accept";

                if (initialStatus == "accepted")
                {
                    runtime.AcceptedByPeer = true;
                }
                else if (initialStatus == "declined")
                {
                    job.Status = "declined";
                    job.FinishedAtMs = NetworkDiscovery.UnixNowMs();
                    Emit("transfer", CloneJob(runtime));
                    return;
                }
                else
                {
                    // Wait for peer acceptance decision (up to 5 minutes)
                    int waited = 0;
                    while (!runtime.DecisionEvent.WaitOne(500))
                    {
                        if (job.CancelRequested)
                        {
                            NotifyPeerCancel(job);
                            job.Status = "cancelled";
                            job.FinishedAtMs = NetworkDiscovery.UnixNowMs();
                            Emit("transfer", CloneJob(runtime));
                            return;
                        }
                        waited += 500;
                        if (waited > 300000)
                        {
                            throw new TimeoutException("Timed out waiting for peer to accept.");
                        }
                    }

                    if (!runtime.AcceptedByPeer)
                    {
                        job.Status = "declined";
                        job.Error = runtime.DeclineReason;
                        job.FinishedAtMs = NetworkDiscovery.UnixNowMs();
                        Emit("transfer", CloneJob(runtime));
                        return;
                    }
                }

                job.Status = "transferring";
                job.StartedAtMs = NetworkDiscovery.UnixNowMs();
                runtime.LastSampleTickMs = job.StartedAtMs;
                Emit("transfer", CloneJob(runtime));

                if (job.TotalBytes > 0)
                {
                    StreamChunksParallel(runtime);
                }

                if (job.CancelRequested)
                {
                    NotifyPeerCancel(job);
                    job.Status = "cancelled";
                    job.FinishedAtMs = NetworkDiscovery.UnixNowMs();
                    Emit("transfer", CloneJob(runtime));
                    return;
                }

                List<Dictionary<string, object>> checksums = null;
                if (job.VerifySha256)
                {
                    job.Status = "verifying";
                    Emit("transfer", CloneJob(runtime));
                    checksums = ComputeFileChecksums(job);
                }

                PostPeerJson(job.PeerIp, job.PeerControlPort, "/peer/transfer/complete", new Dictionary<string, object>
                {
                    { "transferId", job.Id },
                    { "checksums", checksums }
                });

                long endMs = NetworkDiscovery.UnixNowMs();
                job.FinishedAtMs = endMs;
                job.BytesTransferred = job.TotalBytes;
                double elapsedSec = Math.Max(0.001, (endMs - job.StartedAtMs) / 1000.0);
                job.AverageMbps = Math.Round((job.TotalBytes * 8.0) / elapsedSec / 1000000.0, 2);
                if (job.AverageMbps > job.PeakMbps) job.PeakMbps = job.AverageMbps;
                job.CurrentMbps = 0;
                job.EtaSeconds = 0;
                job.Status = "completed";
                Emit("transfer", CloneJob(runtime));
            }
            catch (Exception ex)
            {
                if (job.CancelRequested)
                {
                    job.Status = "cancelled";
                }
                else
                {
                    FailJob(runtime, ex.Message);
                }
            }
            finally
            {
                if (deleteTempAfter)
                {
                    for (int i = 0; i < job.Files.Count; i++)
                    {
                        try { if (File.Exists(job.Files[i].LocalPath)) File.Delete(job.Files[i].LocalPath); } catch { }
                    }
                }
            }
        }

        private struct ChunkWorkItem
        {
            public int FileIndex;
            public long Offset;
            public long Length;
        }

        private void StreamChunksParallel(TransferRuntimeState runtime)
        {
            TransferJob job = runtime.Job;
            var queue = new Queue<ChunkWorkItem>();
            for (int i = 0; i < job.Files.Count; i++)
            {
                TransferFileItem f = job.Files[i];
                if (f.Size <= 0) continue;
                if (f.Size <= ChunkSliceBytes)
                {
                    queue.Enqueue(new ChunkWorkItem { FileIndex = i, Offset = 0, Length = f.Size });
                }
                else
                {
                    long off = 0;
                    while (off < f.Size)
                    {
                        long len = Math.Min(ChunkSliceBytes, f.Size - off);
                        queue.Enqueue(new ChunkWorkItem { FileIndex = i, Offset = off, Length = len });
                        off += len;
                    }
                }
            }

            int workerCount = Math.Min(job.Streams, Math.Max(1, queue.Count));
            var qLock = new object();
            Exception firstError = null;
            var errLock = new object();
            var doneEvents = new ManualResetEvent[workerCount];

            for (int w = 0; w < workerCount; w++)
            {
                doneEvents[w] = new ManualResetEvent(false);
                int workerIdx = w;
                Thread t = new Thread(delegate()
                {
                    byte[] header = new byte[64];
                    byte[] ioBuf = new byte[BufferBytes];
                    TcpClient client = null;
                    var openFiles = new Dictionary<int, FileStream>();
                    try
                    {
                        client = new TcpClient();
                        client.NoDelay = true;
                        client.SendBufferSize = SocketBufferBytes;
                        client.ReceiveBufferSize = 65536;
                        client.SendTimeout = 60000;
                        client.ReceiveTimeout = 60000;
                        client.Connect(job.PeerIp, job.PeerDataPort);

                        NetworkStream net = client.GetStream();

                        while (!job.CancelRequested)
                        {
                            ChunkWorkItem item;
                            lock (qLock)
                            {
                                if (queue.Count == 0) break;
                                item = queue.Dequeue();
                            }

                            TransferFileItem fileItem = job.Files[item.FileIndex];
                            FileStream fs;
                            if (!openFiles.TryGetValue(item.FileIndex, out fs))
                            {
                                fs = new FileStream(
                                    fileItem.LocalPath,
                                    FileMode.Open,
                                    FileAccess.Read,
                                    FileShare.Read,
                                    BufferBytes,
                                    FileOptions.SequentialScan
                                );
                                openFiles[item.FileIndex] = fs;
                            }

                            if (fs.Position != item.Offset)
                            {
                                fs.Seek(item.Offset, SeekOrigin.Begin);
                            }

                            WriteFrameHeader(header, FrameTypeChunk, job.Id, item.FileIndex, item.Offset, item.Length);
                            net.Write(header, 0, 64);

                            long remaining = item.Length;
                            while (remaining > 0)
                            {
                                if (job.CancelRequested) throw new OperationCanceledException("Cancelled.");
                                int toRead = remaining > ioBuf.Length ? ioBuf.Length : (int)remaining;
                                int read = fs.Read(ioBuf, 0, toRead);
                                if (read <= 0) throw new EndOfStreamException("Local file truncated during transfer.");
                                net.Write(ioBuf, 0, read);
                                remaining -= read;
                                Interlocked.Add(ref runtime.BytesTransferred, read);
                                lock (fileItem)
                                {
                                    fileItem.BytesTransferred += read;
                                }
                            }
                        }

                        if (!job.CancelRequested)
                        {
                            WriteFrameHeader(header, FrameTypeDone, job.Id, 0, 0, 0);
                            net.Write(header, 0, 64);
                            net.Flush();

                            int ack = net.ReadByte();
                            if (ack != 0x06)
                            {
                                throw new IOException("Peer did not acknowledge stream flush.");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        lock (errLock)
                        {
                            if (firstError == null) firstError = ex;
                        }
                    }
                    finally
                    {
                        foreach (FileStream fs in openFiles.Values)
                        {
                            try { fs.Dispose(); } catch { }
                        }
                        try { if (client != null) client.Close(); } catch { }
                        doneEvents[workerIdx].Set();
                    }
                });
                t.IsBackground = true;
                t.Name = "LanBeam-Stream-" + workerIdx;
                t.Start();
            }

            for (int w = 0; w < workerCount; w++)
            {
                doneEvents[w].WaitOne();
                doneEvents[w].Dispose();
            }

            if (firstError != null && !job.CancelRequested)
            {
                throw firstError;
            }
        }

        private List<Dictionary<string, object>> ComputeFileChecksums(TransferJob job)
        {
            var list = new List<Dictionary<string, object>>();
            for (int i = 0; i < job.Files.Count; i++)
            {
                if (job.CancelRequested) break;
                TransferFileItem f = job.Files[i];
                string hex = ComputeSha256Hex(f.LocalPath);
                f.Sha256 = hex;
                f.Verified = true;
                list.Add(new Dictionary<string, object>
                {
                    { "index", f.Index },
                    { "sha256", hex }
                });
            }
            return list;
        }

        private static string ComputeSha256Hex(string filePath)
        {
            using (var sha = new SHA256Cng())
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, FileOptions.SequentialScan))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public string HandleIncomingOffer(Dictionary<string, object> offer, string remoteIp)
        {
            string transferId = Convert.ToString(offer["transferId"]);
            string senderId = Convert.ToString(offer["senderId"]);
            string senderName = offer.ContainsKey("senderName") ? Convert.ToString(offer["senderName"]) : remoteIp;
            int senderControlPort = offer.ContainsKey("senderControlPort") ? Convert.ToInt32(offer["senderControlPort"]) : 48720;
            int streams = offer.ContainsKey("streams") ? Convert.ToInt32(offer["streams"]) : 4;
            long totalBytes = offer.ContainsKey("totalBytes") ? Convert.ToInt64(offer["totalBytes"]) : 0;
            bool verify = offer.ContainsKey("verifySha256") && Convert.ToBoolean(offer["verifySha256"]);

            var rawFiles = offer["files"] as System.Collections.ArrayList;
            var items = new List<TransferFileItem>();
            if (rawFiles != null)
            {
                for (int i = 0; i < rawFiles.Count; i++)
                {
                    var f = rawFiles[i] as Dictionary<string, object>;
                    if (f == null) continue;
                    string safeRel = PathSafety.SanitizeRelativePath(Convert.ToString(f["relativePath"]));
                    items.Add(new TransferFileItem
                    {
                        Index = f.ContainsKey("index") ? Convert.ToInt32(f["index"]) : i,
                        RelativePath = safeRel,
                        Size = Convert.ToInt64(f["size"])
                    });
                }
            }

            Directory.CreateDirectory(_settings.DownloadDir);
            var job = new TransferJob
            {
                Id = transferId,
                Direction = "receive",
                PeerId = senderId,
                PeerName = senderName,
                PeerIp = remoteIp,
                PeerControlPort = senderControlPort,
                PeerDataPort = _settings.DataPort,
                Status = _settings.AutoAccept ? "transferring" : "pending_accept",
                Streams = streams,
                TotalBytes = totalBytes,
                CreatedAtMs = NetworkDiscovery.UnixNowMs(),
                SaveDir = _settings.DownloadDir,
                VerifySha256 = verify,
                Files = items
            };

            var runtime = new TransferRuntimeState { Job = job };
            if (_settings.AutoAccept)
            {
                PrepareReceiveFiles(job);
                job.StartedAtMs = NetworkDiscovery.UnixNowMs();
                runtime.LastSampleTickMs = job.StartedAtMs;
            }

            lock (_jobsLock)
            {
                _states[job.Id] = runtime;
                _jobOrder.Add(job.Id);
            }
            Emit("transfer", CloneJob(runtime));
            return job.Status == "transferring" ? "accepted" : "pending_accept";
        }

        private void PrepareReceiveFiles(TransferJob job)
        {
            Directory.CreateDirectory(job.SaveDir);
            for (int i = 0; i < job.Files.Count; i++)
            {
                TransferFileItem f = job.Files[i];
                string desired = Path.Combine(job.SaveDir, f.RelativePath);
                string parent = Path.GetDirectoryName(desired);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                string unique = PathSafety.GetUniqueFilePath(desired);
                f.LocalPath = unique;
                using (var fs = new FileStream(unique, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
                {
                    if (f.Size > 0) fs.SetLength(f.Size);
                }
            }
        }

        public TransferJob AcceptIncomingTransfer(string transferId)
        {
            TransferRuntimeState runtime;
            lock (_jobsLock)
            {
                if (!_states.TryGetValue(transferId, out runtime)) throw new Exception("Transfer not found.");
            }
            if (runtime.Job.Direction != "receive" || runtime.Job.Status != "pending_accept")
            {
                return CloneJob(runtime);
            }

            PrepareReceiveFiles(runtime.Job);
            runtime.Job.Status = "transferring";
            runtime.Job.StartedAtMs = NetworkDiscovery.UnixNowMs();
            runtime.LastSampleTickMs = runtime.Job.StartedAtMs;
            Emit("transfer", CloneJob(runtime));

            PostPeerJson(runtime.Job.PeerIp, runtime.Job.PeerControlPort, "/peer/transfer/decision", new Dictionary<string, object>
            {
                { "transferId", runtime.Job.Id },
                { "accepted", true }
            });

            return CloneJob(runtime);
        }

        public TransferJob DeclineIncomingTransfer(string transferId)
        {
            TransferRuntimeState runtime;
            lock (_jobsLock)
            {
                if (!_states.TryGetValue(transferId, out runtime)) throw new Exception("Transfer not found.");
            }
            runtime.Job.Status = "declined";
            runtime.Job.FinishedAtMs = NetworkDiscovery.UnixNowMs();
            Emit("transfer", CloneJob(runtime));

            try
            {
                PostPeerJson(runtime.Job.PeerIp, runtime.Job.PeerControlPort, "/peer/transfer/decision", new Dictionary<string, object>
                {
                    { "transferId", runtime.Job.Id },
                    { "accepted", false },
                    { "reason", "Declined by recipient" }
                });
            }
            catch { }

            return CloneJob(runtime);
        }

        public void HandlePeerDecision(string transferId, bool accepted, string reason)
        {
            TransferRuntimeState runtime;
            lock (_jobsLock)
            {
                if (!_states.TryGetValue(transferId, out runtime)) return;
            }
            runtime.AcceptedByPeer = accepted;
            runtime.DeclineReason = reason;
            runtime.DecisionEvent.Set();
        }

        public void HandleIncomingComplete(string transferId, System.Collections.ArrayList checksums)
        {
            TransferRuntimeState runtime;
            lock (_jobsLock)
            {
                if (!_states.TryGetValue(transferId, out runtime)) return;
            }
            TransferJob job = runtime.Job;
            if (job.Status == "cancelled" || job.Status == "failed") return;

            if (job.VerifySha256 && checksums != null)
            {
                job.Status = "verifying";
                Emit("transfer", CloneJob(runtime));

                var expectedMap = new Dictionary<int, string>();
                for (int i = 0; i < checksums.Count; i++)
                {
                    var item = checksums[i] as Dictionary<string, object>;
                    if (item == null) continue;
                    expectedMap[Convert.ToInt32(item["index"])] = Convert.ToString(item["sha256"]);
                }

                for (int i = 0; i < job.Files.Count; i++)
                {
                    TransferFileItem f = job.Files[i];
                    string expected;
                    if (expectedMap.TryGetValue(f.Index, out expected))
                    {
                        string actual = ComputeSha256Hex(f.LocalPath);
                        f.Sha256 = actual;
                        f.Verified = string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
                        if (!f.Verified)
                        {
                            FailJob(runtime, "Checksum mismatch on " + f.RelativePath);
                            return;
                        }
                    }
                }
            }

            long endMs = NetworkDiscovery.UnixNowMs();
            job.FinishedAtMs = endMs;
            job.BytesTransferred = job.TotalBytes;
            double elapsedSec = Math.Max(0.001, (endMs - Math.Max(job.StartedAtMs, job.CreatedAtMs)) / 1000.0);
            job.AverageMbps = Math.Round((job.TotalBytes * 8.0) / elapsedSec / 1000000.0, 2);
            if (job.AverageMbps > job.PeakMbps) job.PeakMbps = job.AverageMbps;
            job.CurrentMbps = 0;
            job.EtaSeconds = 0;
            job.Status = "completed";
            Emit("transfer", CloneJob(runtime));
        }

        public TransferJob CancelTransfer(string transferId, bool notifyPeer)
        {
            TransferRuntimeState runtime;
            lock (_jobsLock)
            {
                if (!_states.TryGetValue(transferId, out runtime)) throw new Exception("Transfer not found.");
            }
            runtime.Job.CancelRequested = true;
            runtime.Job.Status = "cancelled";
            runtime.Job.FinishedAtMs = NetworkDiscovery.UnixNowMs();
            runtime.DecisionEvent.Set();
            Emit("transfer", CloneJob(runtime));
            if (notifyPeer) NotifyPeerCancel(runtime.Job);
            return CloneJob(runtime);
        }

        private void NotifyPeerCancel(TransferJob job)
        {
            try
            {
                PostPeerJson(job.PeerIp, job.PeerControlPort, "/peer/transfer/cancel", new Dictionary<string, object>
                {
                    { "transferId", job.Id }
                });
            }
            catch { }
        }

        private void FailJob(TransferRuntimeState runtime, string error)
        {
            runtime.Job.Status = "failed";
            runtime.Job.Error = error;
            runtime.Job.CurrentMbps = 0;
            runtime.Job.FinishedAtMs = NetworkDiscovery.UnixNowMs();
            Emit("transfer", CloneJob(runtime));
        }

        private void TelemetryLoop()
        {
            while (_running)
            {
                Thread.Sleep(250);
                long now = NetworkDiscovery.UnixNowMs();
                var activeUpdates = new List<TransferJob>();

                lock (_jobsLock)
                {
                    foreach (TransferRuntimeState st in _states.Values)
                    {
                        if (st.Job.Status != "transferring") continue;

                        long bytes = Interlocked.Read(ref st.BytesTransferred);
                        long dtMs = Math.Max(1, now - st.LastSampleTickMs);
                        long dBytes = Math.Max(0, bytes - st.LastSampleBytes);

                        double curMbps = (dBytes * 8.0) / (dtMs / 1000.0) / 1000000.0;
                        double totalSec = Math.Max(0.001, (now - st.Job.StartedAtMs) / 1000.0);
                        double avgMbps = (bytes * 8.0) / totalSec / 1000000.0;

                        st.Job.BytesTransferred = Math.Min(bytes, st.Job.TotalBytes);
                        st.Job.CurrentMbps = Math.Round(curMbps, 2);
                        st.Job.AverageMbps = Math.Round(avgMbps, 2);
                        if (st.Job.CurrentMbps > st.Job.PeakMbps) st.Job.PeakMbps = st.Job.CurrentMbps;

                        long remainingBytes = Math.Max(0, st.Job.TotalBytes - bytes);
                        double bytesPerSec = avgMbps * 1000000.0 / 8.0;
                        st.Job.EtaSeconds = bytesPerSec > 100 ? Math.Round(remainingBytes / bytesPerSec, 1) : 0;

                        st.LastSampleBytes = bytes;
                        st.LastSampleTickMs = now;
                        activeUpdates.Add(CloneJob(st));
                    }
                }

                for (int i = 0; i < activeUpdates.Count; i++)
                {
                    Emit("transfer", activeUpdates[i]);
                }
            }
        }

        private static string PostPeerJson(string ip, int port, string path, object payload)
        {
            string url = string.Format("http://{0}:{1}{2}", ip, port, path);
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json; charset=utf-8";
            req.Timeout = 8000;
            req.ReadWriteTimeout = 8000;
            byte[] data = Encoding.UTF8.GetBytes(JsonHelper.Serialize(payload));
            req.ContentLength = data.Length;
            using (Stream s = req.GetRequestStream())
            {
                s.Write(data, 0, data.Length);
            }
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        private static TransferJob CloneJob(TransferRuntimeState st)
        {
            TransferJob src = st.Job;
            var files = new List<TransferFileItem>(src.Files.Count);
            for (int i = 0; i < src.Files.Count; i++)
            {
                TransferFileItem f = src.Files[i];
                long fBytes;
                lock (f) { fBytes = f.BytesTransferred; }
                files.Add(new TransferFileItem
                {
                    Index = f.Index,
                    RelativePath = f.RelativePath,
                    LocalPath = f.LocalPath,
                    Size = f.Size,
                    BytesTransferred = fBytes,
                    Sha256 = f.Sha256,
                    Verified = f.Verified
                });
            }
            return new TransferJob
            {
                Id = src.Id,
                Direction = src.Direction,
                PeerId = src.PeerId,
                PeerName = src.PeerName,
                PeerIp = src.PeerIp,
                PeerControlPort = src.PeerControlPort,
                PeerDataPort = src.PeerDataPort,
                Status = src.Status,
                Error = src.Error,
                Streams = src.Streams,
                TotalBytes = src.TotalBytes,
                BytesTransferred = Math.Min(Interlocked.Read(ref st.BytesTransferred), src.TotalBytes),
                CurrentMbps = src.CurrentMbps,
                AverageMbps = src.AverageMbps,
                PeakMbps = src.PeakMbps,
                EtaSeconds = src.EtaSeconds,
                CreatedAtMs = src.CreatedAtMs,
                StartedAtMs = src.StartedAtMs,
                FinishedAtMs = src.FinishedAtMs,
                SaveDir = src.SaveDir,
                VerifySha256 = src.VerifySha256,
                Files = files
            };
        }

        public void Dispose()
        {
            _running = false;
            try { if (_dataListener != null) _dataListener.Stop(); } catch { }
        }
    }
}
