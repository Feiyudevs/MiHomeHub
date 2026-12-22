// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using MiHomeHub.Services;
using MiHomeHub.Services.Profile;
using MiHomeHub.Services.WebDav;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 云端备份回归：设备名清洗与文件命名、保留数量按设备分组、配置加密与备份包明文约定、
/// 按分类导出、以及 WebDAV 客户端对本地测试服务端的 MKCOL/PROPFIND/PUT/GET/DELETE 链路。
/// </summary>
public class WebDavBackupTests
{
    [Fact]
    public void SanitizeDeviceName_DropsIllegalCharsAndLimitsLength()
    {
        Assert.Equal("", WebDavBackupStore.SanitizeDeviceName(""));
        Assert.Equal("", WebDavBackupStore.SanitizeDeviceName("  ...--- "));
        Assert.Equal("书房-电脑", WebDavBackupStore.SanitizeDeviceName("  书房   电脑 "));
        Assert.Equal("a_b_c", WebDavBackupStore.SanitizeDeviceName("a/b:c"));
        Assert.Equal("x_y", WebDavBackupStore.SanitizeDeviceName(".x?y."));
        Assert.Equal(24, WebDavBackupStore.SanitizeDeviceName(new string('长', 40)).Length);
    }

    [Fact]
    public void FileName_RoundTripsDeviceAndTime()
    {
        var time = new DateTime(2026, 12, 22, 10, 30, 45);
        var name = WebDavBackupStore.BuildManualFileName(time, "书房 电脑");

        Assert.Equal("mihomehub-backup-2026-12-22_103045-书房-电脑.zip", name);
        Assert.True(WebDavBackupStore.IsBackupFileName(name));
        Assert.True(WebDavBackupStore.HasManualTime(name));
        Assert.Equal("书房-电脑", WebDavBackupStore.ParseDeviceName(name));
        Assert.Equal(time, WebDavBackupStore.ParseFileTime(name));

        var emptyDevice = WebDavBackupStore.BuildManualFileName(time, "  ");
        Assert.Equal("mihomehub-backup-2026-12-22_103045.zip", emptyDevice);
        Assert.Equal("", WebDavBackupStore.ParseDeviceName(emptyDevice));

        Assert.False(WebDavBackupStore.IsBackupFileName("other.zip"));
        Assert.False(WebDavBackupStore.IsBackupFileName(null));
        Assert.Null(WebDavBackupStore.ParseFileTime("other.zip"));
    }

    [Fact]
    public void SelectExpiredBackups_GroupsByDeviceAndNeverTouchesOthers()
    {
        var names = new[]
        {
            "mihomehub-backup-2026-12-20_100000-书房.zip",
            "mihomehub-backup-2026-12-21_100000-书房.zip",
            "mihomehub-backup-2026-12-22_100000-书房.zip",
            "mihomehub-backup-2026-12-22_100000-客厅.zip",
            "mihomehub-backup-2026-12-21.zip",
            "mihomehub-backup-2026-12-22.zip",
            "other.zip",
        };

        Assert.Equal(new[] { "mihomehub-backup-2026-12-20_100000-书房.zip" },
            WebDavBackupService.SelectExpiredBackups(names, "书房", 2));
        Assert.Equal(new[] { "mihomehub-backup-2026-12-21.zip" },
            WebDavBackupService.SelectExpiredBackups(names, "", 1));
        Assert.Empty(WebDavBackupService.SelectExpiredBackups(names, "书房", 0));
        Assert.Empty(WebDavBackupService.SelectExpiredBackups(names, "厨房", 1));
        Assert.Empty(WebDavBackupService.SelectExpiredBackups(names, "客厅", 1));
    }

    [Fact]
    public void Store_DefaultsAreUnlimitedAndWebDavSettingsUnchecked()
    {
        var config = new WebDavBackupConfig();

        Assert.Equal(0, config.KeepCount);
        var categories = config.SelectedCategories();
        Assert.DoesNotContain(UserDataCategory.WebDav, categories);
        Assert.DoesNotContain(UserDataCategory.Login, categories);
        Assert.Contains(UserDataCategory.Appearance, categories);
        Assert.Contains(UserDataCategory.Utilities, categories);
    }

    [Fact]
    public void Store_EncryptsPasswordAtRest_ButPackageKeepsPlaintextForRestore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mihomehub-webdav-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var previous = WebDavBackupStore.OverridePath;
        WebDavBackupStore.OverridePath = Path.Combine(dir, "webdav-backup.json");
        try
        {
            var config = new WebDavBackupConfig
            {
                Url = "https://dav.example.com/dav/",
                Username = "alice",
                Password = "app-password-123",
                RemoteDir = "Backups/Home",
                DeviceName = "书房电脑",
                KeepCount = 5,
                LastBackupAt = "2026-12-22 10:30",
                LastBackupSuccess = true,
                LastBackupMessage = "备份成功 · 1.2 MB",
            };
            config.SetSelectedCategories(new[] { UserDataCategory.Appearance, UserDataCategory.WebDav });
            config.LoginAccountSelection["1001"] = true;
            config.LoginAccountSelection["1002"] = false;

            WebDavBackupStore.Save(config);
            var raw = File.ReadAllText(WebDavBackupStore.ConfigPath);
            Assert.DoesNotContain("app-password-123", raw);

            var loaded = WebDavBackupStore.Load();
            Assert.Equal("https://dav.example.com/dav/", loaded.Url);
            Assert.Equal("alice", loaded.Username);
            Assert.Equal("app-password-123", loaded.Password);
            Assert.Equal("Backups/Home", loaded.RemoteDir);
            Assert.Equal("书房电脑", loaded.DeviceName);
            Assert.Equal(5, loaded.KeepCount);
            Assert.True(loaded.LastBackupSuccess);
            Assert.Contains(UserDataCategory.WebDav, loaded.SelectedCategories());
            Assert.DoesNotContain(UserDataCategory.Naming, loaded.SelectedCategories());
            Assert.True(loaded.LoginAccountSelection["1001"]);
            Assert.False(loaded.LoginAccountSelection["1002"]);

            var packageText = Encoding.UTF8.GetString(WebDavBackupStore.BuildPackageJsonBytes());
            Assert.Contains("\"password\": \"app-password-123\"", packageText);
            Assert.DoesNotContain("lastBackupMessage", packageText);

            WebDavBackupStore.ImportPackageBytes(Encoding.UTF8.GetBytes("""
                {
                  "url": "https://other.example.com/dav/",
                  "username": "bob",
                  "password": "other-password",
                  "remoteDir": "MiHomeHub",
                  "deviceName": "新电脑",
                  "keepCount": 3,
                  "selectedCategories": ["appearance", "webdav"]
                }
                """));
            var imported = WebDavBackupStore.Load();
            Assert.Equal("https://other.example.com/dav/", imported.Url);
            Assert.Equal("bob", imported.Username);
            Assert.Equal("other-password", imported.Password);
            Assert.Equal("新电脑", imported.DeviceName);
            Assert.Equal(3, imported.KeepCount);
            Assert.Contains(UserDataCategory.WebDav, imported.SelectedCategories());
            Assert.DoesNotContain("other-password", File.ReadAllText(WebDavBackupStore.ConfigPath));
        }
        finally
        {
            WebDavBackupStore.OverridePath = previous;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Export_SelectedCategories_IncludesWebDavOnlyWhenRequested()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mihomehub-webdav-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var previous = WebDavBackupStore.OverridePath;
        WebDavBackupStore.OverridePath = Path.Combine(dir, "webdav-backup.json");
        try
        {
            var config = new WebDavBackupConfig
            {
                Url = "https://dav.example.com/dav/",
                Username = "alice",
                Password = "app-password-123",
                DeviceName = "书房电脑",
            };
            WebDavBackupStore.Save(config);

            var zip = Path.Combine(dir, "selected.zip");
            var exported = UserDataPackage.Export(zip, new[]
            {
                UserDataCategory.Appearance,
                UserDataCategory.Naming,
                UserDataCategory.WebDav,
            }, "书房电脑");

            Assert.Contains(UserDataCategory.Appearance, exported);
            Assert.Contains(UserDataCategory.Naming, exported);
            Assert.Contains(UserDataCategory.WebDav, exported);
            Assert.DoesNotContain(UserDataCategory.Ordering, exported);

            using (var archive = ZipFile.OpenRead(zip))
            {
                var manifestNode = JsonNode.Parse(ReadEntry(archive, "manifest.json"))!.AsObject();
                Assert.Equal(UserDataPackage.SchemaVersion, manifestNode["schemaVersion"]!.GetValue<int>());
                Assert.Equal("书房电脑", manifestNode["deviceName"]!.GetValue<string>());
                var categories = manifestNode["categories"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
                Assert.Contains("appearance", categories);
                Assert.Contains("naming", categories);
                Assert.Contains("webdav", categories);
                Assert.DoesNotContain("ordering", categories);

                var appJson = JsonNode.Parse(ReadEntry(archive, "profile/app.json"))!.AsObject();
                Assert.NotNull(appJson["cardShadow"]);
                Assert.NotNull(appJson["deviceNames"]);
                Assert.Null(appJson["roomOrder"]);

                var webdav = JsonNode.Parse(ReadEntry(archive, "profile/webdav-backup.json"))!.AsObject();
                Assert.Equal("app-password-123", webdav["password"]!.GetValue<string>());
            }

            var info = UserDataPackage.Inspect(zip);
            Assert.Contains(UserDataCategory.WebDav, info.Categories);
            Assert.DoesNotContain(UserDataCategory.Icons, info.Categories);

            // 本机默认导出不带 WebDAV 设置
            var localZip = Path.Combine(dir, "local.zip");
            UserDataPackage.Export(localZip);
            var localCategories = UserDataPackage.Inspect(localZip).Categories;
            Assert.DoesNotContain(UserDataCategory.WebDav, localCategories);
            Assert.DoesNotContain(UserDataCategory.Login, localCategories);
        }
        finally
        {
            WebDavBackupStore.OverridePath = previous;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LoginPortable_SelectsAccounts_AndReprotectsForLocalMachine()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mihomehub-login-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var authPath = Path.Combine(dir, "auth.json");
            var accountsPath = Path.Combine(dir, "accounts.json");
            var authPlain = """{"userId":"1001","passToken":"pass-1001","serviceToken":"service-1001"}""";
            var accountsPlain = """
                [
                  {"uid":"1001","nick":"甲账号","auth":{"userId":"1001","passToken":"pass-1001"}},
                  {"uid":"1002","nick":"乙账号","auth":{"userId":"1002","passToken":"pass-1002"}}
                ]
                """;
            File.WriteAllText(authPath, SecretStore.Protect(authPlain)!);
            File.WriteAllText(accountsPath, SecretStore.Protect(accountsPlain)!);

            // 只勾选非当前账号：不带 auth.json，账号列表只留 1002，包内可读明文供新机还原
            var partial = UserDataLogin.BuildPortableEntry(authPath, accountsPath, new[] { "1002" });
            Assert.NotNull(partial.Entry);
            var partialText = Encoding.UTF8.GetString(partial.Entry!);
            Assert.Contains("pass-1002", partialText);
            Assert.DoesNotContain("pass-1001", partialText);
            var meta = Assert.Single(partial.Accounts);
            Assert.Equal("1002", meta.Uid);
            Assert.Equal("乙账号", meta.Label);
            Assert.False(meta.Active);

            var auth2 = Path.Combine(dir, "new", "auth.json");
            var accounts2 = Path.Combine(dir, "new", "accounts.json");
            var backedUp = new List<string>();
            var count = UserDataLogin.ImportPortableEntry(
                partial.Entry!, auth2, accounts2, backedUp.Add, new[] { "1002" });
            Assert.Equal(2, count);
            // 只选了非当前账号，还原后该账号成为当前登录，新电脑直接可用
            Assert.True(SecretStore.IsProtected(File.ReadAllText(auth2)));
            var restoredAuth = SecretStore.Unprotect(File.ReadAllText(auth2))!;
            Assert.Contains("pass-1002", restoredAuth);
            Assert.DoesNotContain("pass-1001", restoredAuth);
            var newAccountsRaw = File.ReadAllText(accounts2);
            Assert.DoesNotContain("乙账号", newAccountsRaw); // 落盘必须重新加密，不是明文
            Assert.True(SecretStore.IsProtected(newAccountsRaw));
            var restoredAccounts = SecretStore.Unprotect(newAccountsRaw)!;
            Assert.Contains("1002", restoredAccounts);
            Assert.DoesNotContain("1001", restoredAccounts);

            // 全选：auth 与两个账号都在，当前账号标记为 Active
            var all = UserDataLogin.BuildPortableEntry(authPath, accountsPath);
            Assert.NotNull(all.Entry);
            var allText = Encoding.UTF8.GetString(all.Entry!);
            Assert.Contains("pass-1001", allText);
            Assert.Contains("pass-1002", allText);
            Assert.Equal(2, all.Accounts.Count);
            Assert.True(all.Accounts.Single(a => a.Uid == "1001").Active);
            Assert.False(all.Accounts.Single(a => a.Uid == "1002").Active);

            var auth3 = Path.Combine(dir, "all", "auth.json");
            var accounts3 = Path.Combine(dir, "all", "accounts.json");
            Assert.Equal(2, UserDataLogin.ImportPortableEntry(all.Entry!, auth3, accounts3, _ => { }));
            Assert.True(SecretStore.IsProtected(File.ReadAllText(auth3)));
            Assert.Contains("pass-1001", SecretStore.Unprotect(File.ReadAllText(auth3))!);

            // 只还原当前账号：auth 写回，账号列表只留当前账号
            var auth4 = Path.Combine(dir, "one", "auth.json");
            var accounts4 = Path.Combine(dir, "one", "accounts.json");
            Assert.Equal(2, UserDataLogin.ImportPortableEntry(all.Entry!, auth4, accounts4, _ => { }, new[] { "1001" }));
            var oneAccounts = SecretStore.Unprotect(File.ReadAllText(accounts4))!;
            Assert.Contains("1001", oneAccounts);
            Assert.DoesNotContain("1002", oneAccounts);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Client_And_RemoteList_WorkAgainstLocalWebDavServer()
    {
        await using var server = new MiniWebDavServer("user", "pass");
        using var client = new WebDavClient(server.BaseUrl, "user", "pass");

        await client.TestConnectionAsync("MiHomeHub/子目录");

        var bytes = new byte[] { 1, 2, 3, 4, 5 };
        const string dir = "MiHomeHub/子目录";
        const string fileName = "备份 文件.zip";
        await client.PutAsync($"{dir}/{fileName}", bytes);

        var entries = await client.ListEntriesAsync(dir);
        var entry = Assert.Single(entries);
        Assert.Equal(fileName, entry.Name);
        Assert.Equal(bytes.Length, entry.Size);
        Assert.True(entry.LastModified > DateTimeOffset.MinValue);

        Assert.Equal(bytes, await client.GetBytesAsync($"{dir}/{fileName}"));

        // 列表按时间倒序并解析出设备名
        await client.PutAsync("MiHomeHub/mihomehub-backup-2026-12-20_100000-书房.zip", new byte[] { 1 });
        await client.PutAsync("MiHomeHub/mihomehub-backup-2026-12-22_090000-客厅.zip", new byte[] { 1, 2 });
        var config = new WebDavBackupConfig
        {
            Url = server.BaseUrl,
            Username = "user",
            Password = "pass",
            RemoteDir = "MiHomeHub",
        };
        var list = await WebDavBackupService.ListRemoteBackupsAsync(config);
        Assert.Equal(2, list.Count);
        Assert.Equal("mihomehub-backup-2026-12-22_090000-客厅.zip", list[0].Name);
        Assert.Equal("客厅", list[0].DeviceName);
        Assert.Equal(new DateTime(2026, 12, 22, 9, 0, 0), list[0].Time);
        Assert.True(list[0].Manual);
        Assert.Equal(2, list[0].Size);

        await WebDavBackupService.DeleteRemoteAsync(config, "mihomehub-backup-2026-12-20_100000-书房.zip");
        Assert.Single(await WebDavBackupService.ListRemoteBackupsAsync(config));

        await client.DeleteAsync($"{dir}/{fileName}");
        Assert.Empty(await client.ListEntriesAsync(dir));

        using var wrong = new WebDavClient(server.BaseUrl, "user", "wrong");
        await Assert.ThrowsAsync<IOException>(() => wrong.TestConnectionAsync("MiHomeHub"));
    }

    [Fact]
    public void ValidateConfig_ChecksUrlAndKeepCount()
    {
        Assert.Equal("请先填写 WebDAV 地址", WebDavBackupService.ValidateConfig(new WebDavBackupConfig()));
        Assert.Equal("", WebDavBackupService.ValidateConfig(new WebDavBackupConfig(), requireUrl: false));
        Assert.Contains("http://", WebDavBackupService.ValidateConfig(new WebDavBackupConfig { Url = "ftp://x" }));
        Assert.Equal("", WebDavBackupService.ValidateConfig(new WebDavBackupConfig { Url = "https://dav.example.com" }));
        Assert.Contains("非负", WebDavBackupService.ValidateConfig(
            new WebDavBackupConfig { Url = "https://dav.example.com", KeepCount = -1 }));
    }

    private static string ReadEntry(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name) ?? throw new InvalidOperationException("缺少 " + name);
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>测试用的最小 WebDAV 服务端：只实现客户端会用到的方法，校验 Basic Auth。</summary>
    private sealed class MiniWebDavServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly string _expectedAuth;
        private readonly object _gate = new();
        private readonly HashSet<string> _dirs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);

        public MiniWebDavServer(string username, string password)
        {
            _expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + password));
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}/dav/";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public string BaseUrl { get; }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    break;
                }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                try
                {
                    var request = await ReadRequestAsync(stream);
                    if (request is null) return;
                    var response = HandleRequest(request);
                    await stream.WriteAsync(response);
                    await stream.FlushAsync();
                }
                catch
                {
                    // 测试客户端断开时忽略
                }
            }
        }

        private sealed record HttpRequest(string Method, string Target, Dictionary<string, string> Headers, byte[] Body);

        private static async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream)
        {
            var headerBytes = new List<byte>();
            var one = new byte[1];
            while (true)
            {
                var read = await stream.ReadAsync(one);
                if (read == 0) return null;
                headerBytes.Add(one[0]);
                var count = headerBytes.Count;
                if (count >= 4 &&
                    headerBytes[count - 4] == '\r' && headerBytes[count - 3] == '\n' &&
                    headerBytes[count - 2] == '\r' && headerBytes[count - 1] == '\n')
                    break;
            }

            var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return null;
            var parts = lines[0].Split(' ');
            if (parts.Length < 2) return null;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }

            var length = headers.TryGetValue("Content-Length", out var text) &&
                         int.TryParse(text, out var parsed) ? parsed : 0;
            var body = new byte[length];
            var offset = 0;
            while (offset < length)
            {
                var read = await stream.ReadAsync(body.AsMemory(offset, length - offset));
                if (read == 0) break;
                offset += read;
            }
            return new HttpRequest(parts[0].ToUpperInvariant(), parts[1], headers, body);
        }

        private byte[] HandleRequest(HttpRequest request)
        {
            if (!request.Headers.TryGetValue("Authorization", out var auth) ||
                !string.Equals(auth, _expectedAuth, StringComparison.Ordinal))
                return Response(401, "Unauthorized", "text/plain",
                    Encoding.UTF8.GetBytes("unauthorized"), "WWW-Authenticate: Basic realm=\"test\"\r\n");

            var path = NormalizePath(request.Target);
            switch (request.Method)
            {
                case "MKCOL":
                    lock (_gate)
                    {
                        if (_dirs.Add(path))
                            return Response(201, "Created", null, Array.Empty<byte>());
                        return Response(405, "Method Not Allowed", null, Array.Empty<byte>());
                    }
                case "PUT":
                    lock (_gate) _files[path] = request.Body;
                    return Response(201, "Created", null, Array.Empty<byte>());
                case "GET":
                    lock (_gate)
                    {
                        if (_files.TryGetValue(path, out var data))
                            return Response(200, "OK", "application/zip", data);
                    }
                    return Response(404, "Not Found", null, Array.Empty<byte>());
                case "DELETE":
                    lock (_gate)
                    {
                        if (_files.Remove(path)) return Response(204, "No Content", null, Array.Empty<byte>());
                    }
                    return Response(404, "Not Found", null, Array.Empty<byte>());
                case "PROPFIND":
                    return HandlePropfind(path);
                default:
                    return Response(405, "Method Not Allowed", null, Array.Empty<byte>());
            }
        }

        private byte[] HandlePropfind(string path)
        {
            lock (_gate)
            {
                if (path != "/dav" && !_dirs.Contains(path))
                    return Response(404, "Not Found", null, Array.Empty<byte>());

                var xml = new StringBuilder();
                xml.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?><d:multistatus xmlns:d=\"DAV:\">");
                var prefix = path.TrimEnd('/') + "/";
                foreach (var (name, data) in _files.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    var rest = name[prefix.Length..];
                    if (rest.Length == 0 || rest.Contains('/')) continue;
                    xml.Append("<d:response><d:href>").Append(EncodePath(name)).Append("</d:href>")
                        .Append("<d:propstat><d:prop><d:getcontentlength>").Append(data.Length)
                        .Append("</d:getcontentlength><d:getlastmodified>")
                        .Append(DateTimeOffset.UtcNow.ToString("R"))
                        .Append("</d:getlastmodified><d:resourcetype/></d:prop>")
                        .Append("<d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>");
                }
                xml.Append("</d:multistatus>");
                return Response(207, "Multi-Status", "application/xml; charset=utf-8",
                    Encoding.UTF8.GetBytes(xml.ToString()));
            }
        }

        private static string NormalizePath(string target)
        {
            var query = target.IndexOf('?');
            if (query >= 0) target = target[..query];
            var decoded = Uri.UnescapeDataString(target);
            if (!decoded.StartsWith('/')) decoded = "/" + decoded;
            if (decoded.Length > 1) decoded = decoded.TrimEnd('/');
            return decoded;
        }

        private static string EncodePath(string path)
            => string.Join("/", path.Split('/').Select(Uri.EscapeDataString));

        private static byte[] Response(int code, string reason, string? contentType, byte[] body,
            string extraHeaders = "")
        {
            var head = new StringBuilder();
            head.Append("HTTP/1.1 ").Append(code).Append(' ').Append(reason).Append("\r\n");
            head.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            head.Append("Connection: close\r\n");
            if (contentType is not null) head.Append("Content-Type: ").Append(contentType).Append("\r\n");
            head.Append(extraHeaders);
            head.Append("\r\n");
            var headBytes = Encoding.ASCII.GetBytes(head.ToString());
            var result = new byte[headBytes.Length + body.Length];
            Buffer.BlockCopy(headBytes, 0, result, 0, headBytes.Length);
            Buffer.BlockCopy(body, 0, result, headBytes.Length, body.Length);
            return result;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptLoop; } catch { }
            _cts.Dispose();
        }
    }
}
