using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace ReimsManager.Services;

internal sealed class GuestToolsServer : IAsyncDisposable
{
    private const int MaxClipboardTextBytes = 4 * 1024 * 1024;
    private const int MaxClipboardImageBytes = 32 * 1024 * 1024;
    private const int MaxUploadFileBytes = 512 * 1024 * 1024;
    private static readonly XNamespace DavNs = "DAV:";

    internal sealed record SharedFolderConfig(string Name, string Path, bool ReadOnly);
    internal sealed record SharedDriveConfig(string Name, string VolumeGuid);

    internal sealed record VmShareRegistration(
        string VmId,
        string VmDirectory,
        IReadOnlyList<SharedFolderConfig> Folders,
        IReadOnlyList<SharedDriveConfig> Drives,
        bool AllowClipboardImage = true);

    internal sealed record HostDriveEntry(string Letter, string VolumeGuid, string Label, string DriveFormat);

    internal interface IClipboardBridge
    {
        string? GetText();
        void SetText(string text);
        byte[]? GetPngImage();
        void SetPngImage(byte[] pngBytes);
    }

    private readonly byte[] tokenBytes;
    private readonly string tokenString;
    private readonly TcpListener listener;
    private readonly ConcurrentDictionary<string, VmShareRegistration> registrations = new(StringComparer.Ordinal);
    private readonly IClipboardBridge clipboard;
    private readonly CancellationTokenSource cts = new();
    private readonly Task acceptTask;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string lpszVolumeMountPoint, StringBuilder lpszVolumeName, uint cchBufferLength);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeNameW(string lpszVolumeName, char[] lpszVolumePathNames, uint cchBufferLength, out uint lpcchReturnLength);

    internal GuestToolsServer(IClipboardBridge? clipboardBridge = null, string? fixedToken = null)
    {
        if (string.IsNullOrEmpty(fixedToken)) {
            byte[] raw = RandomNumberGenerator.GetBytes(32);
            tokenString = Convert.ToHexStringLower(raw);
        } else {
            tokenString = fixedToken;
        }
        tokenBytes = Encoding.UTF8.GetBytes(tokenString);
        clipboard = clipboardBridge ?? new WpfClipboardBridge();
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        acceptTask = AcceptLoopAsync(cts.Token);
    }

    internal int Port { get; }
    internal string Token => tokenString;

    internal void RegisterVm(VmShareRegistration registration)
    {
        registrations[registration.VmId] = registration;
    }

    internal void UnregisterVm(string vmId)
    {
        registrations.TryRemove(vmId, out _);
    }

    internal static string ComputeVmId(string vmDirectory)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(vmDirectory).TrimEnd('\\', '/').ToLowerInvariant()));
        return Convert.ToHexStringLower(digest.AsSpan(0, 8));
    }

    internal static IReadOnlyList<HostDriveEntry> EnumerateFixedHostDrives()
    {
        var list = new List<HostDriveEntry>();
        foreach (var drive in DriveInfo.GetDrives()) {
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
            if (!drive.IsReady) continue;
            string root = drive.RootDirectory.FullName;
            if (TryGetVolumeGuidForMountPoint(root, out string guid)) {
                string letter = root.TrimEnd('\\', '/').TrimEnd(':');
                list.Add(new HostDriveEntry(letter, guid, drive.VolumeLabel, drive.DriveFormat));
            }
        }
        return list;
    }

    internal static bool TryGetVolumeGuidForMountPoint(string rootPath, out string volumeGuid)
    {
        volumeGuid = "";
        string mount = rootPath.TrimEnd('\\', '/') + "\\";
        var sb = new StringBuilder(128);
        if (!GetVolumeNameForVolumeMountPointW(mount, sb, (uint)sb.Capacity)) return false;
        volumeGuid = sb.ToString();
        return volumeGuid.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryResolveVolumeGuidPath(string volumeGuid, out string mountRoot)
    {
        mountRoot = "";
        if (!volumeGuid.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) return false;
        string normalized = volumeGuid.EndsWith('\\') ? volumeGuid : volumeGuid + "\\";
        var buf = new char[1024];
        if (!GetVolumePathNamesForVolumeNameW(normalized, buf, (uint)buf.Length, out uint needed) || needed == 0)
            return false;
        int end = Array.IndexOf(buf, '\0');
        string first = end >= 0 ? new string(buf, 0, end) : new string(buf);
        if (string.IsNullOrWhiteSpace(first) || !Directory.Exists(first)) return false;
        mountRoot = first;
        return true;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested) {
            TcpClient client;
            try {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            } catch (OperationCanceledException) {
                break;
            } catch (ObjectDisposedException) {
                break;
            } catch {
                continue;
            }
            _ = HandleConnectionAsync(client, ct);
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken ct)
    {
        using (client) {
            client.ReceiveTimeout = 30_000;
            client.SendTimeout = 30_000;
            using var stream = client.GetStream();
            try {
                while (!ct.IsCancellationRequested) {
                    var req = await ReadHttpRequestAsync(stream, ct).ConfigureAwait(false);
                    if (req is null) break;
                    var resp = await ProcessRequestAsync(req, ct).ConfigureAwait(false);
                    await WriteHttpResponseAsync(stream, resp, req.Method == "HEAD", ct).ConfigureAwait(false);
                    if (!req.KeepAlive || resp.CloseConnection) break;
                }
            } catch {
                // Close connection quietly on malformed/aborted HTTP peer.
            }
        }
    }

    internal sealed record HttpReq(
        string Method,
        string RawTarget,
        Dictionary<string, string> Headers,
        byte[] Body,
        bool KeepAlive);

    internal sealed record HttpResp(
        int Status,
        string Reason,
        Dictionary<string, string> Headers,
        byte[] Body,
        bool CloseConnection = false);

    private static async Task<HttpReq?> ReadHttpRequestAsync(Stream stream, CancellationToken ct)
    {
        var headerBytes = new MemoryStream();
        var one = new byte[1];
        int match = 0;
        while (headerBytes.Length < 65536) {
            int n = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0) return headerBytes.Length == 0 ? null : throw new IOException("Truncated HTTP headers");
            byte b = one[0];
            headerBytes.WriteByte(b);
            if ((match == 0 || match == 2) && b == (byte)'\r') match++;
            else if ((match == 1 || match == 3) && b == (byte)'\n') {
                match++;
                if (match == 4) break;
            } else {
                match = b == (byte)'\r' ? 1 : 0;
            }
        }
        if (match != 4) throw new IOException("HTTP headers exceed 64 KiB");

        string headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
        string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
        string[] reqLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (reqLine.Length < 2) throw new InvalidDataException("Invalid HTTP request line");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++) {
            if (string.IsNullOrEmpty(lines[i])) break;
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        int contentLen = 0;
        if (headers.TryGetValue("Content-Length", out string? clStr) && int.TryParse(clStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCl)) {
            if (parsedCl < 0 || parsedCl > MaxUploadFileBytes) throw new InvalidDataException("Content-Length out of bounds");
            contentLen = parsedCl;
        }
        byte[] body = contentLen > 0 ? new byte[contentLen] : [];
        int readTotal = 0;
        while (readTotal < contentLen) {
            int n = await stream.ReadAsync(body.AsMemory(readTotal, contentLen - readTotal), ct).ConfigureAwait(false);
            if (n == 0) throw new IOException("Truncated HTTP request body");
            readTotal += n;
        }

        bool close = headers.TryGetValue("Connection", out string? conn) &&
                     conn.Contains("close", StringComparison.OrdinalIgnoreCase);
        bool isHttp10 = reqLine.Length >= 3 && reqLine[2].StartsWith("HTTP/1.0", StringComparison.OrdinalIgnoreCase);
        return new HttpReq(reqLine[0].ToUpperInvariant(), reqLine[1], headers, body, !close && !isHttp10);
    }

    private static async Task WriteHttpResponseAsync(Stream stream, HttpResp resp, bool headOnly, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(resp.Status).Append(' ').Append(resp.Reason).Append("\r\n");
        resp.Headers["Content-Length"] = resp.Body.Length.ToString(CultureInfo.InvariantCulture);
        if (resp.CloseConnection) resp.Headers["Connection"] = "close";
        foreach (var kv in resp.Headers) {
            sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
        }
        sb.Append("\r\n");
        byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        if (!headOnly && resp.Body.Length > 0) {
            await stream.WriteAsync(resp.Body, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal bool IsAuthorized(IReadOnlyDictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Authorization", out string? auth) || string.IsNullOrWhiteSpace(auth))
            return false;
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) {
            byte[] cand = Encoding.UTF8.GetBytes(auth[7..].Trim());
            return cand.Length == tokenBytes.Length && CryptographicOperations.FixedTimeEquals(cand, tokenBytes);
        }
        if (auth.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) {
            try {
                byte[] decoded = Convert.FromBase64String(auth[6..].Trim());
                string pair = Encoding.UTF8.GetString(decoded);
                int idx = pair.IndexOf(':');
                if (idx < 0) return false;
                string userPart = pair[..idx];
                string passPart = pair[(idx + 1)..];
                byte[] uBytes = Encoding.UTF8.GetBytes(userPart);
                byte[] pBytes = Encoding.UTF8.GetBytes(passPart);
                return (pBytes.Length == tokenBytes.Length && CryptographicOperations.FixedTimeEquals(pBytes, tokenBytes)) ||
                       (uBytes.Length == tokenBytes.Length && CryptographicOperations.FixedTimeEquals(uBytes, tokenBytes));
            } catch {
                return false;
            }
        }
        return false;
    }

    internal Task<HttpResp> ProcessRequestAsync(HttpReq req, CancellationToken ct)
    {
        if (!IsAuthorized(req.Headers)) {
            return Task.FromResult(new HttpResp(
                401, "Unauthorized",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                    ["WWW-Authenticate"] = "Basic realm=\"Reims Guest Tools\", Bearer",
                    ["Content-Type"] = "text/plain; charset=utf-8"
                },
                Encoding.UTF8.GetBytes("Unauthorized")));
        }

        string path = req.RawTarget;
        int q = path.IndexOf('?');
        if (q >= 0) path = path[..q];

        if (path == "/v1/status" && req.Method is "GET" or "HEAD") {
            var json = new JsonObject {
                ["schema"] = 1,
                ["port"] = Port,
                ["vms"] = new JsonArray(registrations.Keys.OrderBy(x => x, StringComparer.Ordinal).Select(k => (JsonNode)JsonValue.Create(k)!).ToArray())
            }.ToJsonString();
            return Task.FromResult(JsonResponse(200, "OK", json));
        }

        if (path == "/v1/clipboard/text") {
            return Task.FromResult(HandleClipboardText(req));
        }
        if (path == "/v1/clipboard/image") {
            return Task.FromResult(HandleClipboardImage(req));
        }
        if (path.StartsWith("/dav/", StringComparison.Ordinal) || path == "/dav") {
            return Task.FromResult(HandleWebDav(req, path));
        }
        return Task.FromResult(TextResponse(404, "Not Found", "Not Found"));
    }

    private HttpResp HandleClipboardText(HttpReq req)
    {
        if (req.Method is "GET" or "HEAD") {
            string? text = clipboard.GetText();
            if (text is null) return new HttpResp(204, "No Content", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []);
            byte[] payload = Encoding.UTF8.GetBytes(text);
            string etag = $"\"{Convert.ToHexStringLower(SHA256.HashData(payload))}\"";
            if (req.Headers.TryGetValue("If-None-Match", out string? inm) && string.Equals(inm.Trim(), etag, StringComparison.Ordinal)) {
                return new HttpResp(304, "Not Modified", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                    ["ETag"] = etag
                }, []);
            }
            return new HttpResp(200, "OK", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                ["Content-Type"] = "text/plain; charset=utf-8",
                ["ETag"] = etag
            }, payload);
        }
        if (req.Method is "POST" or "PUT") {
            if (req.Body.Length > MaxClipboardTextBytes) return TextResponse(413, "Payload Too Large", "Text exceeds limit.");
            string text = Encoding.UTF8.GetString(req.Body);
            clipboard.SetText(text);
            return TextResponse(200, "OK", "ok");
        }
        return TextResponse(405, "Method Not Allowed", "Method Not Allowed");
    }

    private HttpResp HandleClipboardImage(HttpReq req)
    {
        if (req.Method is "GET" or "HEAD") {
            byte[]? png = clipboard.GetPngImage();
            if (png is null || png.Length == 0) return new HttpResp(204, "No Content", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []);
            string etag = $"\"{Convert.ToHexStringLower(SHA256.HashData(png))}\"";
            if (req.Headers.TryGetValue("If-None-Match", out string? inm) && string.Equals(inm.Trim(), etag, StringComparison.Ordinal)) {
                return new HttpResp(304, "Not Modified", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                    ["ETag"] = etag
                }, []);
            }
            return new HttpResp(200, "OK", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                ["Content-Type"] = "image/png",
                ["ETag"] = etag
            }, png);
        }
        if (req.Method is "POST" or "PUT") {
            if (req.Body.Length == 0 || req.Body.Length > MaxClipboardImageBytes)
                return TextResponse(400, "Bad Request", "Invalid PNG payload size.");
            if (!LooksLikePng(req.Body))
                return TextResponse(415, "Unsupported Media Type", "Expected valid PNG image.");
            clipboard.SetPngImage(req.Body);
            return TextResponse(200, "OK", "ok");
        }
        return TextResponse(405, "Method Not Allowed", "Method Not Allowed");
    }

    internal static bool LooksLikePng(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 24 &&
        bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
        bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

    private HttpResp HandleWebDav(HttpReq req, string rawPath)
    {
        string decoded = Uri.UnescapeDataString(rawPath);
        string[] segs = decoded.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // segs[0] == "dav"
        if (segs.Length == 1) {
            return TextResponse(403, "Forbidden", "Listing all VMs over /dav/ root is forbidden.");
        }

        string vmId = segs[1];
        if (!registrations.TryGetValue(vmId, out var vm)) {
            return TextResponse(404, "Not Found", "Unknown VM share namespace.");
        }

        if (req.Method == "OPTIONS") {
            bool inDrives = segs.Length >= 3 && string.Equals(segs[2], "drives", StringComparison.Ordinal);
            string allow = inDrives
                ? "OPTIONS, GET, HEAD, PROPFIND"
                : "OPTIONS, GET, HEAD, PUT, DELETE, MKCOL, MOVE, COPY, PROPFIND, LOCK, UNLOCK";
            return new HttpResp(200, "OK", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                ["DAV"] = "1, 2",
                ["Allow"] = allow,
                ["MS-Author-Via"] = "DAV"
            }, []);
        }

        // Virtual root: /dav/<vm>/
        if (segs.Length == 2) {
            if (req.Method == "PROPFIND") {
                int depth = ParseDavDepth(req.Headers, out bool validDepth);
                if (!validDepth || depth > 1) return TextResponse(403, "Forbidden", "Depth must be 0 or 1.");
                var entries = new List<DavEntry> {
                    new($"/{segs[0]}/{vmId}/", true, 0, DateTimeOffset.UtcNow, true)
                };
                if (depth >= 1) {
                    foreach (var f in vm.Folders)
                        entries.Add(new($"/{segs[0]}/{vmId}/{Uri.EscapeDataString(f.Name)}/", true, 0, DateTimeOffset.UtcNow, f.ReadOnly));
                    if (vm.Drives.Count > 0)
                        entries.Add(new($"/{segs[0]}/{vmId}/drives/", true, 0, DateTimeOffset.UtcNow, true));
                }
                return XmlDavResponse(entries);
            }
            return req.Method is "GET" or "HEAD"
                ? TextResponse(200, "OK", "Reims WebDAV root")
                : TextResponse(403, "Forbidden", "Cannot modify root.");
        }

        string shareSeg = segs[2];
        string[] subSegs = segs[3..];
        if (string.Equals(shareSeg, "drives", StringComparison.Ordinal)) {
            return HandleDrivesDav(req, vm, subSegs);
        }

        var folder = vm.Folders.FirstOrDefault(f => string.Equals(f.Name, shareSeg, StringComparison.OrdinalIgnoreCase));
        if (folder is null) return TextResponse(404, "Not Found", "Share not found.");
        return HandleFilesystemDav(req, $"/dav/{vmId}/{Uri.EscapeDataString(folder.Name)}", folder.Path, subSegs, folder.ReadOnly);
    }

    private HttpResp HandleDrivesDav(HttpReq req, VmShareRegistration vm, string[] subSegs)
    {
        if (req.Method is not ("GET" or "HEAD" or "PROPFIND" or "OPTIONS")) {
            return TextResponse(403, "Forbidden", "Host drives are strictly read-only.");
        }

        if (subSegs.Length == 0) {
            if (req.Method == "PROPFIND") {
                int depth = ParseDavDepth(req.Headers, out bool validDepth);
                if (!validDepth || depth > 1) return TextResponse(403, "Forbidden", "Depth must be 0 or 1.");
                var entries = new List<DavEntry> {
                    new($"/dav/{vm.VmId}/drives/", true, 0, DateTimeOffset.UtcNow, true)
                };
                if (depth >= 1) {
                    foreach (var d in vm.Drives)
                        entries.Add(new($"/dav/{vm.VmId}/drives/{Uri.EscapeDataString(d.Name)}/", true, 0, DateTimeOffset.UtcNow, true));
                }
                return XmlDavResponse(entries);
            }
            return TextResponse(200, "OK", "Reims Read-Only Host Drives");
        }

        string driveName = subSegs[0];
        var driveCfg = vm.Drives.FirstOrDefault(d => string.Equals(d.Name, driveName, StringComparison.OrdinalIgnoreCase));
        if (driveCfg is null) return TextResponse(404, "Not Found", "Drive share not configured.");
        if (!TryResolveVolumeGuidPath(driveCfg.VolumeGuid, out string mountRoot)) {
            return TextResponse(403, "Forbidden", "Pinned Volume GUID is unavailable or unmounted.");
        }
        return HandleFilesystemDav(req, $"/dav/{vm.VmId}/drives/{Uri.EscapeDataString(driveCfg.Name)}", mountRoot, subSegs[1..], readOnly: true);
    }

    private static HttpResp HandleFilesystemDav(HttpReq req, string davPrefix, string rootDir, string[] relSegs, bool readOnly)
    {
        if (!Directory.Exists(rootDir)) return TextResponse(404, "Not Found", "Share root missing.");
        if (readOnly && req.Method is not ("GET" or "HEAD" or "PROPFIND" or "OPTIONS")) {
            return TextResponse(403, "Forbidden", "Share is read-only.");
        }

        string? resolved = ResolveSafePath(rootDir, relSegs, allowMissingLeaf: req.Method is "PUT" or "MKCOL" or "MOVE" or "COPY", out bool blockedReparse);
        if (blockedReparse) return TextResponse(403, "Forbidden", "Reparse points and symlinks are blocked.");
        if (resolved is null) return TextResponse(403, "Forbidden", "Invalid share path.");

        if (req.Method is "LOCK") {
            string token = $"opaquelocktoken:{Guid.NewGuid():D}";
            string xml = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <D:prop xmlns:D="DAV:"><D:lockdiscovery><D:activelock>
                  <D:locktype><D:write/></D:locktype>
                  <D:lockscope><D:exclusive/></D:lockscope>
                  <D:depth>0</D:depth>
                  <D:timeout>Second-600</D:timeout>
                  <D:locktoken><D:href>{token}</D:href></D:locktoken>
                </D:activelock></D:lockdiscovery></D:prop>
                """;
            return new HttpResp(200, "OK", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                ["Content-Type"] = "application/xml; charset=utf-8",
                ["Lock-Token"] = $"<{token}>"
            }, Encoding.UTF8.GetBytes(xml));
        }
        if (req.Method is "UNLOCK") {
            return new HttpResp(204, "No Content", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []);
        }

        if (req.Method == "PROPFIND") {
            int depth = ParseDavDepth(req.Headers, out bool validDepth);
            if (!validDepth || depth > 1) return TextResponse(403, "Forbidden", "Depth must be 0 or 1.");
            bool isDir = Directory.Exists(resolved);
            bool isFile = !isDir && File.Exists(resolved);
            if (!isDir && !isFile) return TextResponse(404, "Not Found", "Not Found");

            string relHref = relSegs.Length == 0 ? davPrefix + "/" : davPrefix + "/" + string.Join('/', relSegs.Select(Uri.EscapeDataString)) + (isDir ? "/" : "");
            var entries = new List<DavEntry>();
            var selfInfo = isDir ? (FileSystemInfo)new DirectoryInfo(resolved) : new FileInfo(resolved);
            entries.Add(new DavEntry(relHref, isDir, isFile ? ((FileInfo)selfInfo).Length : 0, selfInfo.LastWriteTimeUtc, readOnly));

            if (isDir && depth == 1) {
                try {
                    foreach (var entry in new DirectoryInfo(resolved).EnumerateFileSystemInfos()) {
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if ((entry.Attributes & (FileAttributes.System | FileAttributes.Hidden)) != 0) continue;
                        bool childDir = (entry.Attributes & FileAttributes.Directory) != 0;
                        string childHref = relHref + Uri.EscapeDataString(entry.Name) + (childDir ? "/" : "");
                        long len = childDir ? 0 : ((FileInfo)entry).Length;
                        entries.Add(new DavEntry(childHref, childDir, len, entry.LastWriteTimeUtc, readOnly));
                    }
                } catch {
                    // Skip unreadable directory entries without crashing session.
                }
            }
            return XmlDavResponse(entries);
        }

        if (req.Method is "GET" or "HEAD") {
            if (Directory.Exists(resolved)) return TextResponse(200, "OK", "Directory");
            if (!File.Exists(resolved)) return TextResponse(404, "Not Found", "Not Found");
            byte[] data = File.ReadAllBytes(resolved);
            return new HttpResp(200, "OK", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                ["Content-Type"] = "application/octet-stream",
                ["Last-Modified"] = File.GetLastWriteTimeUtc(resolved).ToString("R", CultureInfo.InvariantCulture)
            }, data);
        }

        if (req.Method == "PUT") {
            if (relSegs.Length == 0 || Directory.Exists(resolved)) return TextResponse(409, "Conflict", "Cannot overwrite directory.");
            string? parent = Path.GetDirectoryName(resolved);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return TextResponse(409, "Conflict", "Parent missing.");
            string tmp = resolved + $".reims-tmp-{Guid.NewGuid():N}";
            try {
                File.WriteAllBytes(tmp, req.Body);
                File.Move(tmp, resolved, overwrite: true);
            } finally {
                if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
            }
            return new HttpResp(201, "Created", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []);
        }

        if (req.Method == "MKCOL") {
            if (Directory.Exists(resolved) || File.Exists(resolved)) return TextResponse(405, "Method Not Allowed", "Already exists.");
            string? parent = Path.GetDirectoryName(resolved);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return TextResponse(409, "Conflict", "Parent missing.");
            Directory.CreateDirectory(resolved);
            return new HttpResp(201, "Created", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []);
        }

        if (req.Method == "DELETE") {
            if (relSegs.Length == 0) return TextResponse(403, "Forbidden", "Cannot delete share root.");
            if (File.Exists(resolved)) { File.Delete(resolved); return new HttpResp(204, "No Content", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []); }
            if (Directory.Exists(resolved)) { Directory.Delete(resolved, recursive: true); return new HttpResp(204, "No Content", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []); }
            return TextResponse(404, "Not Found", "Not Found");
        }

        if (req.Method is "MOVE" or "COPY") {
            if (!req.Headers.TryGetValue("Destination", out string? destHeader) || string.IsNullOrWhiteSpace(destHeader))
                return TextResponse(400, "Bad Request", "Missing Destination.");
            string destPath = Uri.TryCreate(destHeader, UriKind.Absolute, out var abs) ? abs.AbsolutePath : destHeader;
            destPath = Uri.UnescapeDataString(destPath);
            string unescPrefix = Uri.UnescapeDataString(davPrefix).TrimEnd('/');
            if (!destPath.StartsWith(unescPrefix + "/", StringComparison.OrdinalIgnoreCase))
                return TextResponse(403, "Forbidden", "Cross-share MOVE/COPY is forbidden.");
            string[] destSegs = destPath[(unescPrefix.Length + 1)..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            string? destResolved = ResolveSafePath(rootDir, destSegs, allowMissingLeaf: true, out bool destReparse);
            if (destReparse || destResolved is null) return TextResponse(403, "Forbidden", "Invalid destination path.");
            if (!File.Exists(resolved) && !Directory.Exists(resolved)) return TextResponse(404, "Not Found", "Source missing.");

            bool isCopy = req.Method == "COPY";
            if (File.Exists(resolved)) {
                if (isCopy) File.Copy(resolved, destResolved, overwrite: true);
                else File.Move(resolved, destResolved, overwrite: true);
            } else if (!isCopy) {
                Directory.Move(resolved, destResolved);
            } else {
                return TextResponse(501, "Not Implemented", "Recursive directory COPY not implemented.");
            }
            return new HttpResp(201, "Created", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []);
        }

        return TextResponse(405, "Method Not Allowed", "Method Not Allowed");
    }

    internal static string? ResolveSafePath(string rootDir, string[] segments, bool allowMissingLeaf, out bool blockedReparse)
    {
        blockedReparse = false;
        string fullRoot = Path.GetFullPath(rootDir).TrimEnd('\\', '/');
        if (!fullRoot.EndsWith(':')) {
            if (!Directory.Exists(fullRoot)) return null;
            if ((File.GetAttributes(fullRoot) & FileAttributes.ReparsePoint) != 0) {
                blockedReparse = true;
                return null;
            }
        }
        string cur = fullRoot.EndsWith(':') ? fullRoot + "\\" : fullRoot;
        for (int i = 0; i < segments.Length; i++) {
            string seg = segments[i];
            if (seg is "" or "." or ".." || seg.IndexOfAny(['\\', '/', ':']) >= 0) return null;
            cur = Path.Combine(cur, seg);
            bool exists = File.Exists(cur) || Directory.Exists(cur);
            if (exists) {
                if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0) {
                    blockedReparse = true;
                    return null;
                }
            } else if (!allowMissingLeaf || i < segments.Length - 1) {
                return null;
            }
        }
        string fullTarget = Path.GetFullPath(cur);
        string rootPrefix = fullRoot.EndsWith(':') ? fullRoot + "\\" : fullRoot + "\\";
        if (!string.Equals(fullTarget, fullRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) &&
            !fullTarget.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) {
            return null;
        }
        return fullTarget;
    }

    private static int ParseDavDepth(IReadOnlyDictionary<string, string> headers, out bool valid)
    {
        valid = true;
        if (!headers.TryGetValue("Depth", out string? raw)) return 1;
        string d = raw.Trim().ToLowerInvariant();
        if (d == "0") return 0;
        if (d == "1") return 1;
        valid = false;
        return 99;
    }

    private sealed record DavEntry(string Href, bool IsDirectory, long Length, DateTimeOffset LastModified, bool ReadOnly);

    private static HttpResp XmlDavResponse(IEnumerable<DavEntry> entries)
    {
        var multistatus = new XElement(DavNs + "multistatus", new XAttribute(XNamespace.Xmlns + "D", DavNs.NamespaceName));
        foreach (var e in entries) {
            var prop = new XElement(DavNs + "prop",
                new XElement(DavNs + "resourcetype", e.IsDirectory ? new XElement(DavNs + "collection") : null),
                new XElement(DavNs + "getlastmodified", e.LastModified.ToString("R", CultureInfo.InvariantCulture)));
            if (!e.IsDirectory) {
                prop.Add(new XElement(DavNs + "getcontentlength", e.Length.ToString(CultureInfo.InvariantCulture)));
            }
            var response = new XElement(DavNs + "response",
                new XElement(DavNs + "href", e.Href),
                new XElement(DavNs + "propstat",
                    prop,
                    new XElement(DavNs + "status", "HTTP/1.1 200 OK")));
            multistatus.Add(response);
        }
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), multistatus);
        byte[] bytes = Encoding.UTF8.GetBytes(doc.ToString(SaveOptions.DisableFormatting));
        return new HttpResp(207, "Multi-Status", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            ["Content-Type"] = "application/xml; charset=utf-8"
        }, bytes);
    }

    private static HttpResp JsonResponse(int status, string reason, string json) =>
        new(status, reason, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            ["Content-Type"] = "application/json; charset=utf-8"
        }, Encoding.UTF8.GetBytes(json));

    private static HttpResp TextResponse(int status, string reason, string body) =>
        new(status, reason, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            ["Content-Type"] = "text/plain; charset=utf-8"
        }, Encoding.UTF8.GetBytes(body));

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        try { listener.Stop(); } catch { }
        try { await acceptTask.ConfigureAwait(false); } catch { }
        cts.Dispose();
    }

    private sealed class WpfClipboardBridge : IClipboardBridge
    {
        public string? GetText() => InvokeSta(() => Clipboard.ContainsText() ? Clipboard.GetText() : null);
        public void SetText(string text) => InvokeSta(() => { Clipboard.SetText(text); return true; });
        public byte[]? GetPngImage() => InvokeSta(() => {
            if (!Clipboard.ContainsImage()) return null;
            BitmapSource? src = Clipboard.GetImage();
            if (src is null) return null;
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(src));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        });
        public void SetPngImage(byte[] pngBytes) => InvokeSta(() => {
            using var ms = new MemoryStream(pngBytes, writable: false);
            var dec = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (dec.Frames.Count == 0) throw new InvalidDataException("Empty PNG frames.");
            BitmapSource frame = dec.Frames[0];
            frame.Freeze();
            var data = new DataObject();
            data.SetImage(frame);
            if (TryEncodeDibV5(frame) is { } dib) {
                data.SetData(DataFormats.Dib, new MemoryStream(dib, writable: false));
            }
            Clipboard.SetDataObject(data, true);
            return true;
        });

        private static byte[]? TryEncodeDibV5(BitmapSource src)
        {
            var bgra = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth;
            int h = bgra.PixelHeight;
            if (w <= 0 || h <= 0) return null;
            int stride = w * 4;
            byte[] pixels = new byte[checked(stride * h)];
            bgra.CopyPixels(pixels, stride, 0);
            // Bottom-up DIB for standard CF_DIB consumers
            byte[] dib = new byte[40 + pixels.Length];
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(0, 4), 40);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), w);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), h);
            BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14, 2), 32);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(16, 4), 0 /* BI_RGB */);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(20, 4), pixels.Length);
            for (int y = 0; y < h; y++) {
                Buffer.BlockCopy(pixels, (h - 1 - y) * stride, dib, 40 + y * stride, stride);
            }
            return dib;
        }

        private static T InvokeSta<T>(Func<T> func)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return func();
            var disp = Application.Current?.Dispatcher;
            if (disp is not null && !disp.HasShutdownStarted) {
                return disp.Invoke(func);
            }
            T? result = default;
            Exception? error = null;
            var th = new Thread(() => {
                try { result = func(); }
                catch (Exception ex) { error = ex; }
            });
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
            th.Join();
            if (error is not null) throw new InvalidOperationException(error.Message, error);
            return result!;
        }
    }
}
