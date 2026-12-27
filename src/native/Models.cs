using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace LanBeam
{
    public static class JsonHelper
    {
        public static string Serialize(object obj)
        {
            var js = new JavaScriptSerializer();
            js.MaxJsonLength = 64 * 1024 * 1024;
            return js.Serialize(obj);
        }

        public static T Deserialize<T>(string json)
        {
            var js = new JavaScriptSerializer();
            js.MaxJsonLength = 64 * 1024 * 1024;
            return js.Deserialize<T>(json);
        }

        public static Dictionary<string, object> DeserializeDict(string json)
        {
            if (string.IsNullOrEmpty(json)) return new Dictionary<string, object>();
            var js = new JavaScriptSerializer();
            js.MaxJsonLength = 64 * 1024 * 1024;
            var res = js.Deserialize<Dictionary<string, object>>(json);
            return res ?? new Dictionary<string, object>();
        }
    }

    public static class PathSafety
    {
        public static string SanitizeRelativePath(string rawPath)
        {
            if (string.IsNullOrEmpty(rawPath)) return "file.bin";
            string normalized = rawPath.Replace('\\', '/').Trim();
            while (normalized.StartsWith("/")) normalized = normalized.Substring(1);

            string[] parts = normalized.Split(new char[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var safeParts = new List<string>();
            char[] invalid = Path.GetInvalidFileNameChars();

            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (part == "." || part == ".." || part.Length == 0) continue;
                var sb = new StringBuilder(part.Length);
                for (int c = 0; c < part.Length; c++)
                {
                    char ch = part[c];
                    bool bad = false;
                    for (int k = 0; k < invalid.Length; k++)
                    {
                        if (ch == invalid[k]) { bad = true; break; }
                    }
                    if (ch == ':' || ch == '*' || ch == '?' || ch == '"' || ch == '<' || ch == '>' || ch == '|')
                    {
                        bad = true;
                    }
                    sb.Append(bad ? '_' : ch);
                }
                string clean = sb.ToString().Trim();
                if (clean.Length > 0 && clean != "." && clean != "..")
                {
                    safeParts.Add(clean);
                }
            }

            if (safeParts.Count == 0) return "file_" + DateTime.UtcNow.Ticks + ".bin";
            return string.Join(Path.DirectorySeparatorChar.ToString(), safeParts.ToArray());
        }

        public static string GetUniqueFilePath(string desiredFullPath)
        {
            if (!File.Exists(desiredFullPath)) return desiredFullPath;
            string dir = Path.GetDirectoryName(desiredFullPath);
            string name = Path.GetFileNameWithoutExtension(desiredFullPath);
            string ext = Path.GetExtension(desiredFullPath);
            for (int i = 1; i < 10000; i++)
            {
                string candidate = Path.Combine(dir, string.Format("{0} ({1}){2}", name, i, ext));
                if (!File.Exists(candidate)) return candidate;
            }
            return Path.Combine(dir, string.Format("{0}_{1}{2}", name, Guid.NewGuid().ToString("N").Substring(0, 6), ext));
        }
    }

    public class AppSettings
    {
        public string DeviceId { get; set; }
        public string DeviceName { get; set; }
        public string DownloadDir { get; set; }
        public int ControlPort { get; set; }
        public int DiscoveryPort { get; set; }
        public int DataPort { get; set; }
        public int ParallelStreams { get; set; }
        public bool AutoAccept { get; set; }
        public bool VerifySha256 { get; set; }
        public bool AllowWebGuest { get; set; }

        public AppSettings()
        {
            DeviceId = Guid.NewGuid().ToString("N");
            DeviceName = Environment.MachineName;
            DownloadDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LanBeam");
            ControlPort = 48720;
            DiscoveryPort = 48721;
            DataPort = 48722;
            ParallelStreams = 4;
            AutoAccept = false;
            VerifySha256 = false;
            AllowWebGuest = true;
        }
    }

    public class NetworkInterfaceSnapshot
    {
        public string Name { get; set; }
        public string Type { get; set; }
        public string Ip { get; set; }
        public string Broadcast { get; set; }
        public int SpeedMbps { get; set; }
    }

    public class PeerInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string PrimaryIp { get; set; }
        public List<string> Ips { get; set; }
        public int ControlPort { get; set; }
        public int DataPort { get; set; }
        public int LinkSpeedMbps { get; set; }
        public string LinkType { get; set; }
        public string Os { get; set; }
        public string Version { get; set; }
        public bool Manual { get; set; }
        public long LastSeenUnixMs { get; set; }
        public long LastUdpUnixMs { get; set; }
        public string DiscoveryMode { get; set; } // "lan", "tcp", "manual"
        public bool Online { get; set; }

        public PeerInfo()
        {
            Ips = new List<string>();
            Os = "Windows";
            Version = "1.0";
            DiscoveryMode = "lan";
        }
    }

    public class SavedPeerEntry
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string PrimaryIp { get; set; }
        public int ControlPort { get; set; }
        public int DataPort { get; set; }
        public bool Manual { get; set; }
    }

    public class ChatMessage
    {
        public string Id { get; set; }
        public string PeerId { get; set; }
        public string SenderId { get; set; }
        public string SenderName { get; set; }
        public string Channel { get; set; } // "direct" or "broadcast"
        public string Text { get; set; }
        public long TimestampMs { get; set; }
        public bool Outgoing { get; set; }
    }

    public class TransferFileItem
    {
        public int Index { get; set; }
        public string RelativePath { get; set; }
        public string LocalPath { get; set; }
        public long Size { get; set; }
        public long BytesTransferred { get; set; }
        public string Sha256 { get; set; }
        public bool Verified { get; set; }
    }

    public class TransferJob
    {
        public string Id { get; set; }
        public string Direction { get; set; } // "send" or "receive"
        public string PeerId { get; set; }
        public string PeerName { get; set; }
        public string PeerIp { get; set; }
        public int PeerControlPort { get; set; }
        public int PeerDataPort { get; set; }
        public string Status { get; set; } // pending_accept, waiting_peer, transferring, verifying, completed, declined, cancelled, failed
        public string Error { get; set; }
        public int Streams { get; set; }
        public long TotalBytes { get; set; }
        public long BytesTransferred { get; set; }
        public double CurrentMbps { get; set; }
        public double AverageMbps { get; set; }
        public double PeakMbps { get; set; }
        public double EtaSeconds { get; set; }
        public long CreatedAtMs { get; set; }
        public long StartedAtMs { get; set; }
        public long FinishedAtMs { get; set; }
        public string SaveDir { get; set; }
        public bool VerifySha256 { get; set; }
        public List<TransferFileItem> Files { get; set; }

        [ScriptIgnore]
        public volatile bool CancelRequested;

        public TransferJob()
        {
            Files = new List<TransferFileItem>();
        }
    }

    public class DiscoveryBeacon
    {
        public string Proto { get; set; }
        public string Id { get; set; }
        public string Name { get; set; }
        public List<string> Ips { get; set; }
        public int ControlPort { get; set; }
        public int DataPort { get; set; }
        public int LinkSpeedMbps { get; set; }
        public string LinkType { get; set; }
        public string Os { get; set; }
        public string Version { get; set; }

        public DiscoveryBeacon()
        {
            Proto = "lanbeam-v1";
            Ips = new List<string>();
            Os = "Windows";
            Version = "1.0";
        }
    }
}
