using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.App;

internal enum CheckResult { Waiting, Running, Passed, Failed, Skipped, Warning }
internal sealed record ServerCheck(string Name, CheckResult Result, string Detail)
{
    public string Label => Result switch
    {
        CheckResult.Passed => "正常", CheckResult.Failed => "失败", CheckResult.Running => "检查中",
        CheckResult.Skipped => "未检查", CheckResult.Warning => "注意", _ => "等待"
    };
    public string Color => Result switch
    {
        CheckResult.Passed => "#08795E", CheckResult.Failed => "#B43337", CheckResult.Running => "#2867D9",
        CheckResult.Warning => "#94621A", _ => "#60748F"
    };
    public string Mark => Result switch
    {
        CheckResult.Passed => "\uE73E", CheckResult.Failed => "\uE711", CheckResult.Running => "\uE895",
        CheckResult.Warning => "\uE7BA", CheckResult.Skipped => "\uE738", _ => "\uEA3A"
    };
}

internal sealed record DiagnosisReport(string Address, ServerCheck[] Checks, string Summary, DateTimeOffset Time)
{
    internal bool Failed => Checks.Any(c => c.Result == CheckResult.Failed);
    internal string CopyText => string.Join(Environment.NewLine,
        new[] { $"资源管理器 {typeof(ServerDiagnosis).Assembly.GetName().Version!.ToString(3)}  ·  {Time:yyyy-MM-dd HH:mm:ss zzz}", Address }
        .Concat(Checks.Select(c => $"{c.Name} [{c.Label}] {c.Detail}")).Append(Summary));
}

internal static class ServerDiagnosis
{
    private static readonly string[] Stages = ["本机网络", "局域网发现", "端口连接", "服务响应", "服务器身份", "设备登记"];
    internal static ServerCheck[] Initial() => Stages.Select(name => new ServerCheck(name, CheckResult.Waiting, "")).ToArray();

    internal static string Explain(Exception ex, string address)
    {
        var endpoint = Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri : null;
        var where = endpoint?.Authority ?? "目标地址";
        if (ex is WorkspaceException) return ex.Message;
        if (ex is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
            return "HTTPS 握手失败，请核对协议和证书。";
        if (ex is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError })
            return "无法解析服务器名称，请核对域名和 DNS。";
        if (ex.GetBaseException() is SocketException socket)
        {
            var message = socket.SocketErrorCode switch
            {
                SocketError.AccessDenied => "系统拒绝访问，请核对程序的联网权限及防火墙出站规则。",
                SocketError.ConnectionRefused => "连接被拒绝，请核对业务端口和服务是否运行。",
                SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown =>
                    "网络不可达，请核对网卡、VPN 和局域网路由。",
                SocketError.TimedOut => "连接超时，请核对网络和端口放行规则。",
                SocketError.HostNotFound => "找不到主机，请核对服务器名称。",
                _ => "未能建立网络连接，请检查网络及端口。"
            };
            return $"{where}  {message}（{socket.NativeErrorCode}）";
        }
        if (ex is OperationCanceledException or TimeoutException) return $"访问 {where} 超时，请检查地址、端口和网络。";
        if (ex is JsonException or InvalidDataException) return "返回内容与资源管理器服务不兼容，请核对业务端口。";
        if (ex is HttpRequestException) return $"无法访问 {where}，请检查连接和业务端口。";
        return ex.Message;
    }

    internal static string NetworkAdvice(Uri endpoint) => !WorkspaceProtocol.CanUseHttp(endpoint) ?
        "请核对 HTTPS 地址、网络代理与服务器证书。" : endpoint.Port == FeedbackRules.DefaultAdminPort ?
        $"此端口通常用于管理页。请核对业务地址，例如 http://{endpoint.Host}:{FeedbackRules.DefaultApiPort}。" :
        endpoint.IsLoopback ? $"请确认本机资源库服务已启动，业务端口为 TCP {endpoint.Port}。连接其他电脑请改用服务器的局域网 IP。" :
        $"核对客户端出站和服务器入站 TCP {endpoint.Port}。使用 Clash Verge、TUN 或 VPN 时，请检查 {endpoint.Host} 的局域网直连规则。";

    // No join, leave, binding changes or credential export. Only validate an existing session when available.
    internal static async Task<DiagnosisReport> RunAsync(
        string input, ServerBinding? expected, Func<CancellationToken, Task<bool>>? checkSession,
        Action<ServerCheck[]> changed, CancellationToken token)
    {
        var address = WorkspaceProtocol.NormalizeAddress(input);
        var endpoint = new Uri(address);
        var lan = WorkspaceProtocol.CanUseHttp(endpoint);
        var rows = Initial();
        var current = 0;
        void Set(int index, CheckResult result, string text)
        {
            current = index;
            rows[index] = new(Stages[index], result, text);
            changed([.. rows]);
        }
        DiagnosisReport Finish(string summary)
        {
            for (var i = 0; i < rows.Length; i++)
                if (rows[i].Result == CheckResult.Waiting) rows[i] = rows[i] with { Result = CheckResult.Skipped, Detail = "上一步未通过" };
            changed([.. rows]);
            return new(address, rows, summary, DateTimeOffset.Now);
        }
        var discovered = false;
        try
        {
            token.ThrowIfCancellationRequested();
            Set(0, CheckResult.Running, "正在核对网络接口");
            var source = WorkspaceNetwork.PreferredSource(endpoint);
            var local = endpoint.IsLoopback;
            var connected = local || NetworkInterface.GetIsNetworkAvailable();
            Set(0, connected ? CheckResult.Passed : CheckResult.Warning, local ? "本机回环" :
                !connected ? "未检测到活动网卡，继续测试实际连接" : !lan ? "HTTPS，沿用系统代理策略" :
                source != null ? $"同网段直连优先  ·  {source}" : "局域网直连，使用系统路由");

            if (lan && !local)
            {
                Set(1, CheckResult.Running, $"正在等待 UDP {FeedbackRules.DefaultDiscoveryPort} 应答");
                try
                {
                    var found = await FeedbackServerDiscovery.DiscoverAsync(allInterfaces: true, cancellationToken: token);
                    discovered = found.Any(s => s.Address == endpoint.Host && s.ApiPort == endpoint.Port &&
                        (expected == null || s.ServerId == expected.ServerId));
                    Set(1, discovered ? CheckResult.Passed : CheckResult.Warning, discovered ?
                        $"UDP {FeedbackRules.DefaultDiscoveryPort} 收到匹配的应答" : $"UDP {FeedbackRules.DefaultDiscoveryPort} 未收到匹配应答，继续直连");
                }
                catch (Exception ex) when (ex is SocketException or NetworkInformationException)
                { Set(1, CheckResult.Warning, "局域网广播不可用，继续直连"); }
            }
            else Set(1, CheckResult.Skipped, local ? "本机地址不依赖广播" : "HTTPS 地址不依赖广播");

            if (lan)
            {
                Set(2, CheckResult.Running, $"正在连接 TCP {endpoint.Port}");
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(4));
                var sw = Stopwatch.StartNew();
                using var socket = await WorkspaceNetwork.ConnectLanAsync(endpoint, limit.Token);
                var via = ((IPEndPoint)socket.LocalEndPoint!).Address;
                if (via.IsIPv4MappedToIPv6) via = via.MapToIPv4();
                Set(2, CheckResult.Passed, $"{via} → {endpoint.Authority}  ·  {sw.ElapsedMilliseconds} ms");
            }
            else Set(2, CheckResult.Skipped, "随 HTTPS 请求验证，不单独探测代理入口");

            Set(3, CheckResult.Running, "正在读取服务能力");
            using var http = WorkspaceNetwork.CreateClient(TimeSpan.FromSeconds(6));
            var info = await WorkspaceClient.ReadCapabilitiesAsync(http, address, token);
            if (!lan) Set(2, CheckResult.Passed, $"HTTPS {endpoint.Port} 已连接");
            var version = Version.TryParse(info.Version, out var parsed) ? parsed.ToString() : "版本未知";
            Set(3, CheckResult.Passed, $"资源管理器服务端 {version}  ·  {info.Protocol}");
            if (expected != null && (info.ServerId != expected.ServerId ||
                !string.IsNullOrWhiteSpace(expected.PublicKey) && info.PublicKey != expected.PublicKey))
            {
                Set(4, CheckResult.Failed, "地址返回的身份与原记录不符");
                return Finish("请核对服务器地址及身份，原绑定已保留。");
            }
            Set(4, CheckResult.Passed, expected == null ? "服务身份格式有效，首次连接时核对签名" :
                string.IsNullOrWhiteSpace(expected.PublicKey) ? "匹配广播 ID，首次连接时核对签名" : "服务器 ID 和公钥匹配");
            if (checkSession == null)
                Set(5, CheckResult.Skipped, "没有活动会话，诊断不会自动加入服务器");
            else
            {
                Set(5, CheckResult.Running, "核对当前会话");
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                if (!await checkSession(limit.Token))
                {
                    Set(5, CheckResult.Failed, "在线名单中没有当前设备");
                    return Finish("服务器可达，请重新连接以登记本机。");
                }
                Set(5, CheckResult.Passed, "本机已登记，当前会话有效");
            }
            if (lan && !local && !discovered) return Finish("业务连接正常。可按地址直连，自动发现需检查 UDP 广播与网卡设置。");
            return Finish(checkSession == null ? "服务可达。可返回服务器页连接，完成设备登记。" : "连接正常，服务器身份和本机会话均已核对。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or WorkspaceException or IOException
            or InvalidDataException or JsonException or SocketException or NetworkInformationException or TimeoutException)
        {
            var reason = Explain(ex, address);
            Set(current, CheckResult.Failed, reason);
            return Finish(current switch
            {
                2 => NetworkAdvice(endpoint),
                3 when endpoint.Port == FeedbackRules.DefaultAdminPort => NetworkAdvice(endpoint),
                3 => "网络请求未取得有效服务信息，请检查协议、业务端口和代理设置。",
                5 => "服务可访问，请核对本机登记状态和服务器权限，再重新连接。",
                _ => "请核对网络设置后重新检测。"
            });
        }
    }
}
