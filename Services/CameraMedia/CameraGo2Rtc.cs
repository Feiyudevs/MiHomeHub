// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 内置的本地画面源（go2rtc，MIT）。
///
/// 摄像头只肯把画面交给带小米 P2P 握手的一方，米家云端接口里没有视频数据，
/// 所以这里随程序带一份 go2rtc 做协议栈：首次用到时从程序资源里释放到数据目录，
/// 按当前账号和一个随机本机端口生成配置，起一个隐藏进程，用完即退。
/// 用户机器上不需要预装任何东西。
/// </summary>
public static class CameraGo2Rtc
{
    /// <summary>
    /// 内嵌的画面源资源名：各平台都是带音频补丁的本地构建，macOS 按芯片挑 Intel / Apple 芯片那一份。
    /// </summary>
    private static string ResourceName
    {
        get
        {
            if (!OperatingSystem.IsMacOS()) return "MiHomeHub.camera.go2rtc.exe";
            return RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? "MiHomeHub.camera.go2rtc.macos-arm64"
                : "MiHomeHub.camera.go2rtc.macos-amd64";
        }
    }

    /// <summary>释放到数据目录的文件名：Windows 要 .exe 后缀，macOS 不能带后缀才能直接执行。</summary>
    private static string ExeName => OperatingSystem.IsMacOS() ? "go2rtc" : "go2rtc.exe";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

    private static readonly object Gate = new();
    private static Process? _process;
    private static int _apiPort;
    private static int _rtspPort;
    private static string _baseUrl = "";
    private static bool _exitHooked;
    private static IntPtr _job;

    /// <summary>要写进画面源配置的摄像头：did → 型号 / 局域网地址。</summary>
    private static readonly Dictionary<string, StreamEntry> Streams = new(StringComparer.Ordinal);

    /// <summary>当前进程的配置里已经有哪些 did；新来一台不在其中才需要重启画面源。</summary>
    private static readonly HashSet<string> Configured = new(StringComparer.Ordinal);

    private sealed class StreamEntry
    {
        public string Model { get; init; } = "";
        public string Ip { get; init; } = "";
        /// <summary>摄像头只有视频轨（大多数触屏音箱），配置里要带 audio=0。</summary>
        public bool VideoOnly { get; init; }
        /// <summary>家庭屏 6 这类设备：画面源要先主动发 cmdAudioStart，音轨才会出来。</summary>
        public bool StartAudio { get; init; }
    }

    /// <summary>
    /// 这台摄像头的声音在当前机器上能不能接上。
    /// x6a（家庭屏 6）这类设备要靠画面源主动发 cmdAudioStart 才会出音轨。
    /// Windows / macOS 两个平台内置的都是打过这条补丁的本地构建（见 Assets/camera），所以都能接。
    /// </summary>
    public static bool AudioAvailableFor(MijiaDevice device) => true;

    /// <summary>内置版本号，改资源时同步改这里，旧 exe 会被替换。</summary>
    private static readonly string Version = OperatingSystem.IsMacOS()
        ? "1.9.15-x6a-audio2"
        : "1.9.15-x6a-audio1-ptz1";

    private static string VersionStamp => Version;

    /// <summary>两个平台的内置构建都带「主动开麦」补丁。</summary>
    private static bool AudioStartSupported => true;

    public static string BaseUrl
    {
        get { lock (Gate) return _baseUrl; }
    }

    /// <summary>声音走 RTSP 那条路：只有它带音频轨（mp4 里只有视频）。</summary>
    public static string RtspUrl
    {
        get { lock (Gate) return _rtspPort > 0 ? $"rtsp://127.0.0.1:{_rtspPort}" : ""; }
    }

    public static bool IsRunning
    {
        get
        {
            lock (Gate)
            {
                try { return _process is { HasExited: false }; }
                catch { return false; }
            }
        }
    }

    /// <summary>
    /// 先把候选摄像头登记进配置清单（只记，不起进程）：
    /// 之后无论桌面卡先播还是详情页先播，都能一次带上所有流，
    /// 不会因为「这台不在配置里」把正在播的那一路重启掉。
    /// </summary>
    public static void Prime(IEnumerable<MijiaDevice> cameras)
    {
        lock (Gate)
        {
            foreach (var c in cameras)
            {
                if (string.IsNullOrEmpty(c.Did) || string.IsNullOrEmpty(c.LocalIp)) continue;
                Streams[c.Did] = new StreamEntry
                {
                    Model = c.Model,
                    Ip = c.LocalIp,
                    VideoOnly = c.IsCameraVideoOnly,
                    StartAudio = c.IsCameraAudioStart,
                };
            }
        }
    }

    /// <summary>
    /// 确保画面源在跑，并把这台摄像机的流登记进去。返回可直接播放的 api 根地址。
    /// 失败时给出可读原因，界面直接显示。
    /// </summary>
    public static async Task<(bool ok, string baseUrl, string error)> EnsureAsync(
        MijiaDevice device, CancellationToken ct = default)
    {
        var host = MijiaAuth.LoadOrEmpty();
        var uid = host.Auth.UserId;
        var token = host.Auth.PassToken;
        var ip = device.LocalIp;

        if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(token))
            return (false, "", "还没有米家登录态：先在设置里扫码登录一次，画面源要用它去局域网握手。");
        if (string.IsNullOrEmpty(ip))
            return (false, "", "这台摄像机没有局域网地址：先在米家里打开一次，让设备列表带上 localip。");

        string exe;
        try { exe = EnsureBinary(); }
        catch (Exception ex) { return (false, "", $"释放内置画面源失败：{ex.GetBaseException().Message}"); }

        lock (Gate)
        {
            Streams[device.Did] = new StreamEntry
            {
                Model = device.Model,
                Ip = ip,
                VideoOnly = device.IsCameraVideoOnly,
                StartAudio = device.IsCameraAudioStart,
            };

            bool alive;
            try { alive = _process is { HasExited: false }; }
            catch { alive = false; }

            // 进程活着、但配置里没有这一路：只能按新清单重启一次（前面 Prime 过的摄像头已在配置里，不会走到这里）
            if (alive && !Configured.Contains(device.Did))
            {
                StopLocked();
                alive = false;
            }

            if (!alive)
            {
                try
                {
                    StartProcess(exe, uid, token);
                }
                catch (Exception ex)
                {
                    return (false, "", $"启动内置画面源失败：{ex.GetBaseException().Message}");
                }
            }
        }

        var baseUrl = BaseUrl;
        if (!await WaitReadyAsync(baseUrl, ct).ConfigureAwait(false))
            return (false, baseUrl, "内置画面源没有在 8 秒内就绪：端口可能被占用或被安全软件拦了，稍后重试。");

        return (true, baseUrl, "");
    }

    /// <summary>程序退出、或用户停止画面时收掉进程，不留在后台。</summary>
    public static void Stop()
    {
        lock (Gate) StopLocked();
    }

    /// <summary>
    /// 这一路的会话在画面源里握死了（连着几次都开不出来）：重启一次画面源把旧连接全清掉。
    /// 别处还有正在播的流就不动——重启会把它们一起掐断，这种情况下宁可直接报错让用户再点一次。
    /// </summary>
    public static async Task<bool> ResetIfIdleAsync(string exceptDid, CancellationToken ct = default)
    {
        var host = MijiaAuth.LoadOrEmpty();
        var uid = host.Auth.UserId;
        var token = host.Auth.PassToken;
        if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(token)) return false;

        string exe;
        try { exe = EnsureBinary(); }
        catch { return false; }

        string baseUrl;
        lock (Gate)
        {
            if (_process is not { HasExited: false }) return false;
            baseUrl = _baseUrl;
        }
        if (baseUrl.Length == 0) return false;

        if (!await IsIdleAsync(baseUrl, exceptDid, ct).ConfigureAwait(false)) return false;

        lock (Gate)
        {
            try
            {
                StopLocked();
                StartProcess(exe, uid, token);
            }
            catch
            {
                return false;
            }
        }

        var url = BaseUrl;
        return url.Length > 0 && await WaitReadyAsync(url, ct).ConfigureAwait(false);
    }

    /// <summary>除了 <paramref name="exceptDid"/> 这一路，没有别人挂在画面源上（没人正在看画面）。</summary>
    private static async Task<bool> IsIdleAsync(string baseUrl, string exceptDid, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(baseUrl + "/api/streams", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            foreach (var stream in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(stream.Name, exceptDid, StringComparison.Ordinal)) continue;
                if (!stream.Value.TryGetProperty("consumers", out var consumers)) continue;
                if (consumers.ValueKind == JsonValueKind.Array && consumers.GetArrayLength() > 0) return false;
            }
            return true;
        }
        catch
        {
            // 问不出来就不重启，别为了修一路把别的弄断
            return false;
        }
    }

    /// <summary>
    /// 让云台摄像头走一步（1 左 / 2 右 / 3 上 / 4 下），或停下（-1001）。
    /// 命令走这一路流已经握住的 P2P 会话：摄像头只认一条会话，画面没在播就转不了。
    /// 失败原因直接给界面，不抛异常。
    /// </summary>
    public static async Task<string?> MoveAsync(string did, int operation, CancellationToken ct = default)
    {
        string baseUrl;
        lock (Gate) baseUrl = _baseUrl;
        if (baseUrl.Length == 0) return "画面源还没起来";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                $"{baseUrl}/api/xiaomi/motor?src={Uri.EscapeDataString(did)}&operation={operation}");
            // 云台命令是即发即忘的，不需要等设备回 0x113：等了反而把松开时的「停」拖慢
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return body.Trim();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "画面源没响应";
        }
        catch (Exception ex)
        {
            return ex.GetBaseException().Message;
        }
    }

    private static void StopLocked()
    {
        try
        {
            if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // 进程已经被系统回收，忽略
        }
        _process = null;
        _baseUrl = "";
        _apiPort = 0;
        _rtspPort = 0;
        Configured.Clear();
    }

    /// <summary>从程序资源里释放画面源可执行文件，版本变了就覆盖。</summary>
    private static string EnsureBinary()
    {
        var dir = Path.Combine(AppPaths.Dir, "camera");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, ExeName);
        var stamp = Path.Combine(dir, "version.txt");

        var built = File.Exists(stamp) ? File.ReadAllText(stamp).Trim() : "";
        if (File.Exists(exe) && built == VersionStamp)
        {
            EnsureExecutable(exe);
            return exe;
        }

        // 旧的是另一个平台的可执行文件（比如仓库里带着 Windows 那份），先删掉再写
        try { if (File.Exists(exe)) File.Delete(exe); } catch { }

        var asm = typeof(CameraGo2Rtc).Assembly;
        using var stream = asm.GetManifestResourceStream(ResourceName)
                           ?? throw new InvalidOperationException("程序里没有内置的画面源资源");
        using (var file = File.Create(exe))
        {
            stream.CopyTo(file);
        }
        EnsureExecutable(exe);
        File.WriteAllText(stamp, VersionStamp);
        return exe;
    }

    /// <summary>macOS 从资源里写出来的文件默认没有执行位，必须先补上，否则 Process.Start 直接 EACCES。</summary>
    private static void EnsureExecutable(string path)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        try
        {
            var mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute
                                        | UnixFileMode.OtherExecute);
        }
        catch
        {
            // 权限位改不动时让启动报错，别在这儿吞掉真实原因
        }
    }

    private static void StartProcess(string exe, string uid, string token)
    {
        var dir = Path.GetDirectoryName(exe)!;
        var api = FreePort();
        var rtsp = FreePort();
        var webrtc = FreePort();

        var yaml = new StringBuilder();
        yaml.Append("api:\n  listen: \"127.0.0.1:").Append(api).Append("\"\n");
        yaml.Append("rtsp:\n  listen: \"127.0.0.1:").Append(rtsp).Append("\"\n");
        yaml.Append("webrtc:\n  listen: \"127.0.0.1:").Append(webrtc).Append("\"\n");
        yaml.Append("  candidates:\n    - \"127.0.0.1:").Append(webrtc).Append("\"\n");
        yaml.Append("xiaomi:\n  ").Append(uid).Append(": ").Append(token).Append('\n');

        // 一次把登记过的摄像头全写进去：桌面监控卡与详情页各看一台时也不用重启画面源
        Configured.Clear();
        if (Streams.Count == 0)
        {
            yaml.Append("streams: {}\n");
        }
        else
        {
            yaml.Append("streams:\n");
            foreach (var (did, entry) in Streams)
            {
                yaml.Append("  ").Append(did).Append(": \"xiaomi://")
                    .Append(uid).Append(":cn@").Append(entry.Ip)
                    .Append("?did=").Append(did)
                    .Append("&model=").Append(entry.Model);
                // 只有视频轨的设备（多数触屏音箱）：不关音频，画面源会一直等一条不存在的音轨而超时。
                // 家庭屏 6 例外，它靠主动开麦能出音轨，见下面的 startaudio。
                if (entry.VideoOnly || (entry.StartAudio && !AudioStartSupported)) yaml.Append("&audio=0");
                // 家庭屏 6：保留音频，并让画面源主动发 cmdAudioStart 把麦克风打开
                else if (entry.StartAudio) yaml.Append("&startaudio=1");
                yaml.Append("\"\n");
                Configured.Add(did);
            }
        }

        var configPath = Path.Combine(dir, "go2rtc.yaml");
        File.WriteAllText(configPath, yaml.ToString(), new UTF8Encoding(false));
        TryRestrict(configPath);

        var logPath = Path.Combine(dir, "go2rtc.log");
        if (File.Exists(logPath))
        {
            try
            {
                var info = new FileInfo(logPath);
                if (info.Length > 2 * 1024 * 1024) File.Delete(logPath);
            }
            catch
            {
                // 日志清不掉不影响启动
            }
        }

        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-config");
        psi.ArgumentList.Add(configPath);

        // 上一次没退干净的画面源会一直占着摄像机的 P2P 会话（摄像头只认一条），
        // 新的一路再握手就可能被拒。程序被强杀时 Job Object 不一定来得及收，
        // 所以每次起之前先按 pid 文件收掉上一份，两个平台都做。
        KillStale(dir);

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("启动画面源进程失败");
        WritePid(dir, proc.Id);
        // 上一个实例可能还没放掉日志文件：写不进去也不能挡住启动
        StreamWriter? log = null;
        try { log = new StreamWriter(logPath, append: true) { AutoFlush = true }; }
        catch { log = null; }
        if (log != null)
        {
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
        }
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) => { try { log?.Dispose(); } catch { } };

        if (!_exitHooked)
        {
            _exitHooked = true;
            // 主进程无论怎么退出，内置画面源都跟着走，不给用户留后台进程。
            AppDomain.CurrentDomain.ProcessExit += (_, __) => Stop();
        }

        // 进程被强杀时 ProcessExit 不会执行，用 Job Object 兜住：句柄一关，子进程跟着结束。
        // macOS 没有 Job Object，靠进程组 + 退出时 Stop() 兜底。
        if (!OperatingSystem.IsMacOS())
        {
            try
            {
                if (_job == IntPtr.Zero)
                {
                    _job = CreateJobObject(IntPtr.Zero, null);
                    var info = new JobObjectExtendedLimitInformation();
                    info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
                    SetInformationJobObject(_job, JobObjectExtendedLimitInformationClass, ref info,
                        (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>());
                }
                if (_job != IntPtr.Zero) AssignProcessToJobObject(_job, proc.Handle);
            }
            catch
            {
                // 加不进 Job 时还有 ProcessExit 兜底，不影响播放
            }
        }

        _process = proc;
        _apiPort = api;
        _rtspPort = rtsp;
        _baseUrl = $"http://127.0.0.1:{api}";
    }

    /// <summary>上次没退干净的实例：按 pid 文件找，活着的直接收掉，免得占着端口和摄像头连接数。</summary>
    private static void KillStale(string dir)
    {
        try
        {
            var pidPath = Path.Combine(dir, "go2rtc.pid");
            if (!File.Exists(pidPath)) return;
            var text = File.ReadAllText(pidPath).Trim();
            File.Delete(pidPath);
            if (!int.TryParse(text, out var pid) || pid <= 1) return;
            if (pid == Environment.ProcessId) return;

            using var old = Process.GetProcessById(pid);
            // 只认自己释放出来的那份：同名但别的路径的进程不动
            if (IsOurBinary(old, dir))
                old.Kill(entireProcessTree: true);
        }
        catch
        {
            // 找不到 / 已经退出 / 没权限，都当没有遗留
        }
    }

    /// <summary>这个进程是不是数据目录里那份画面源（按名字 + 所在目录认，不按前缀通配）。</summary>
    private static bool IsOurBinary(Process p, string dir)
    {
        var name = Path.GetFileNameWithoutExtension(Path.Combine(dir, ExeName));
        if (!string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase)) return false;

        try
        {
            var path = p.MainModule?.FileName;
            if (path == null) return true;
            return string.Equals(Path.GetDirectoryName(path), dir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // 拿不到模块路径时按名字认：这个数据目录下只会有这一份
            return true;
        }
    }

    private static void WritePid(string dir, int pid)
    {
        try { File.WriteAllText(Path.Combine(dir, "go2rtc.pid"), pid.ToString()); }
        catch { }
    }

    private static async Task<bool> WaitReadyAsync(string baseUrl, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++)
        {
            try
            {
                using var resp = await Http.GetAsync(baseUrl + "/api/streams", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode) return true;
            }
            catch
            {
                // 还没起来，继续等
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        return false;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>配置里带着会话令牌，只给当前账户读写。</summary>
    private static void TryRestrict(string path)
    {
        try
        {
            var user = WindowsIdentity.GetCurrent().User;
            if (user == null) return;
            var info = new FileInfo(path);
            var acl = info.GetAccessControl();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.Read | FileSystemRights.Write,
                InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(acl);
        }
        catch
        {
            // 收紧失败不阻塞播放
        }
    }

    /// <summary>
    /// 本机能不能解 HEVC：Media Foundation 要有一个已注册的解码器，Windows 上就是那个 HEVC 组件；
    /// 显卡支持硬解只代表能加速，替代不了解码器本身（组件没装时 SourceReader 会找不到解码器）。
    /// </summary>
    public static bool HasHevcDecoder()
    {
        try
        {
            return HevcSupportProbe.IsAvailable();
        }
        catch
        {
            return false;
        }
    }

    // ===== Job Object：父进程死掉时子进程一起结束 =====
    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass,
        ref JobObjectExtendedLimitInformation info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}

/// <summary>只做一件事：问系统有没有可用的 HEVC 解码器，不解帧。</summary>
internal static class HevcSupportProbe
{
    public static bool IsAvailable()
    {
        // Windows 上的 HEVC 解码能力来自那个系统组件（OEM 机器常预装，零售机要装一次）。
        // 显卡支持硬解只影响快慢，不构成「能解」：组件没装时 SourceReader 直接找不到解码器。
        return CameraVideoDecoder.CanUseSoftwareMft();
    }
}

