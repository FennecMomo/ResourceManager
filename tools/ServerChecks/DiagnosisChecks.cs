using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private sealed class CountingProxy : IWebProxy
    {
        public int Calls;
        public ICredentials? Credentials { get; set; }
        public Uri GetProxy(Uri destination) { Calls++; return new Uri("http://127.0.0.1:1"); }
        public bool IsBypassed(Uri host) { Calls++; return false; }
    }

    private static async Task CheckDiagnosis(MainWindow window, MainWindow.ServerTabRow row, NodeStore store, WorkspaceClient client)
    {
        var before = row.Session!;
        var original = store.GetServerBindings().Select(b => b.Id).Order().ToArray();
        var previousProxy = HttpClient.DefaultProxy;
        var proxy = new CountingProxy();
        try
        {
            HttpClient.DefaultProxy = proxy;
            using var directClient = WorkspaceNetwork.CreateClient(TimeSpan.FromSeconds(3));
            var capabilities = await WorkspaceClient.ReadCapabilitiesAsync(directClient, row.Address, default);
            Require(capabilities.ServerId == row.Binding.ServerId && proxy.Calls == 0, "HTTP direct transport never invokes the system proxy");
        }
        finally { HttpClient.DefaultProxy = previousProxy; }
        var ctx = window.DiagnosisContext(row.Address);
        var report = await ServerDiagnosis.RunAsync(row.Address, ctx.Binding, ctx.Session, _ => { }, default);
        Require(!report.Failed && report.Checks.Length == 6 && report.Checks[5].Result == CheckResult.Passed &&
            report.Checks[1].Result == CheckResult.Skipped && before == row.Session,
            "diagnosis validates a live session, no additional registration or disconnect");
        Require(!report.CopyText.Contains(before.Token) && !report.CopyText.Contains(row.Binding.PublicKey) &&
            !report.CopyText.Contains(store.GetSettings().Profile.DeviceId), "report excludes credentials and device identifiers");
        var control = await window.HandleLocalControlAsync(new(1, "diagnoseServer", Environment.ProcessId, null, row.Binding.ServerId), default);
        Require(control.Success && control.Data!.ToString()!.Contains("已登记"), "read-only client diagnostic command uses an existing binding");
        var unknown = await window.HandleLocalControlAsync(new(1, "diagnoseServer", Environment.ProcessId, row.Address), default);
        Require(!unknown.Success && unknown.Error == "unknown_server", "control cannot supply an arbitrary address");
        var script = new ServerDiagnosisWindow(row.Address, window.DiagnosisContext);
        await script.CheckAsync();
        Require(script.CopyButton.IsEnabled && !script.IsVisible && script.Summary.Text.Contains("连接正常"), "diagnostic panel works offscreen");
        RenderOperation(script, "server-diagnosis-ok");
        var mismatch = await ServerDiagnosis.RunAsync(row.Address, row.Binding with { PublicKey = "other" },
            _ => throw new Exception("untrusted endpoint used session"), _ => { }, default);
        Require(mismatch.Failed && mismatch.Checks[4].Result == CheckResult.Failed &&
            mismatch.Checks[5].Result == CheckResult.Skipped, "mismatched identity stops before registration test");
        var manual = await ServerDiagnosis.RunAsync(row.Address, null, null, _ => { }, default);
        Require(!manual.Failed && manual.Checks[5].Result == CheckResult.Skipped && row.Session == before, "manual diagnosis does not join");
        var expired = await ServerDiagnosis.RunAsync(row.Address, row.Binding, _ => throw new WorkspaceException("会话过期", HttpStatusCode.Unauthorized), _ => { }, default);
        Require(expired.Failed && expired.Checks[5].Result == CheckResult.Failed, "expired session reported separately from connectivity");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await ServerDiagnosis.RunAsync(row.Address, null, null, _ => { }, cancelled.Token); throw new Exception("cancellation ignored"); }
        catch (OperationCanceledException) { Require(true, "closing a check respects cancellation"); }

        using var closed = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        closed.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)closed.LocalEndPoint!).Port;
        var address = $"http://127.0.0.1:{port}";
        var ad = new FeedbackServerAdvertisement(FeedbackRules.DiscoveryProtocol, "response",
            Guid.NewGuid().ToString("N"), "测试办公室", port, "0.9.0", "127.0.0.1");
        var unavailable = (await MainWindow.ProbeServersAsync([ad])).Single();
        Require(!unavailable.Verified && unavailable.Status == "已发现 · 连接失败" && unavailable.Address == address &&
            unavailable.Detail.Contains(port.ToString()) && !unavailable.CanUpload, "UDP candidate remains visible even when TCP refuses connection");
        var failed = await ServerDiagnosis.RunAsync(address, unavailable.Binding, null, _ => { }, default);
        Require(failed.Failed && failed.Checks[2].Result == CheckResult.Failed && failed.Checks.Skip(3).All(x => x.Result == CheckResult.Skipped)
            && failed.CopyText.Contains($"TCP {port}") && !failed.CopyText.Contains("Clash Verge"), "failed TCP prevents misleading HTTP and identity checks");
        Require(ServerDiagnosis.NetworkAdvice(new Uri("http://192.168.3.120:37644")).Contains("Clash Verge") &&
            ServerDiagnosis.NetworkAdvice(new Uri("http://192.168.3.120:37646")).Contains("37644"),
            "LAN advice distinguishes proxy routing from mistaken administration port");
        script.Endpoint.Text = address;
        Require(!script.CopyButton.IsEnabled, "editing address invalidates prior report");
        script.Present(failed);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        RenderOperation(script, "server-diagnosis-refused");
        script.Endpoint.Text = "http://192.0.2.1";
        await script.CheckAsync();
        Require(!script.CopyButton.IsEnabled && script.Summary.Text.Contains("https://"), "rejects public HTTP before any connections");
        script.Close();

        var info = await client.InspectAsync(row.Address);
        var validation = new DiscoveryResponse(info, info);
        using var http = new HttpClient(validation);
        var lan = ad with { ServerId = info.ServerId, Name = "untrusted", Address = "192.168.3.120", ApiPort = 41234 };
        var good = await MainWindow.ProbeServerAsync(http, lan, false, default);
        Require(good is { Verified: true } && good.Address == "http://192.168.3.120:41234" && good.Name == info.Name &&
            validation.Requests.Count == 1, "valid LAN candidates retain real service identity and advertised port");
        Require(await MainWindow.ProbeServerAsync(http, lan with { ServerId = ad.ServerId }, false, default) == null,
            "identity mismatch must not create a verified or failed row");
        validation.Requests.Clear();
        var secure = await MainWindow.ProbeServerAsync(http, lan with { Address = "192.0.2.15" }, false, default);
        Require(secure?.Address == "https://192.0.2.15" && validation.Requests.All(u => u.StartsWith("https://")), "public discovery stays HTTPS");
        Require(ServerDiagnosis.Explain(new SocketException((int)SocketError.AccessDenied), address).Contains("防火墙") &&
            ServerDiagnosis.Explain(new TimeoutException(), address).Contains("超时"), "firewall refusal and timeout have different explanations");

        window.NavList.SelectedValue = "7";
        typeof(MainWindow).GetField("discoveredServers", Private)!.SetValue(window, new[] { unavailable, unavailable });
        typeof(MainWindow).GetMethod("RefreshServerDirectory", Private)!.Invoke(window, null);
        window.ServerList.SelectedItem = unavailable;
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(1010, 660));
        root.Arrange(new Rect(0, 0, 1010, 660));
        root.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(window.ServerDirectory.Count == 3 && window.ServerDiagnose.ActualWidth > 50 &&
            window.ServerDiagnose.TranslatePoint(new Point(window.ServerDiagnose.ActualWidth, 0), root).X <
            window.ServerUploadButton.TranslatePoint(new Point(), root).X && window.ConnectSelected.Content.ToString() == "重试连接",
            "diagnosis accessible at minimum client width, failed candidate deduplicated");
        bool tested = false;
        var edit = new ServerAddressDialog(null, (_, _) => Task.CompletedTask, unavailable, (_, a) => tested = a == address);
        var test = (Button)((DockPanel)((StackPanel)edit.Content).Children[^1]).Children[0];
        test.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(tested && !edit.IsVisible, "manual address dialog diagnoses its entered endpoint");
        edit.Close();
        Require(original.SequenceEqual(store.GetServerBindings().Select(b => b.Id).Order()) && before == row.Session &&
            !window.IsVisible, "all diagnostic operations preserve bindings, sessions and UI visibility");

        // Clear only these two synthetic bindings to check eligibility for first-server auto-connect.
        foreach (var connected in window.Servers.ToArray())
        {
            await (Task)typeof(MainWindow).GetMethod("StopServerAsync", Private)!.Invoke(window, [connected])!;
            store.RemoveServerBinding(connected.Binding.Id);
            window.Servers.Remove(connected);
        }
        window.ServerList.SelectedItem = null;
        typeof(MainWindow).GetField("userSelectedServer", Private)!.SetValue(window, false);
        var real = MainWindow.ServerTabRow.Candidate(info, row.Address);
        var stale = MainWindow.ServerTabRow.Unreachable(ad with { ServerId = info.ServerId }, row.Address, "连接失败");
        await window.TryAutoConnectAsync([stale], default);
        Require(window.Servers.Count == 0 && store.GetServerBindings().Count == 0, "failed candidate never joins or saves automatically");
        await window.TryAutoConnectAsync([stale, real], default);
        await Until(() => window.Servers.Any(s => s.Status == "在线"));
        Require(window.Servers.Single().Binding.PublicKey == info.PublicKey, "first verified server remains eligible after failed candidate");
    }
}
