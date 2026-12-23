using System.Windows;
using System.Windows.Media;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class ServerDiagnosisWindow : Window
{
    private readonly Func<string, (ServerBinding? Binding, Func<CancellationToken, Task<bool>>? Session)> resolve;
    private CancellationTokenSource? checking;
    private DiagnosisReport? report;

    internal ServerDiagnosisWindow(string address, Func<string, (ServerBinding?, Func<CancellationToken, Task<bool>>?)> resolve)
    {
        InitializeComponent();
        MaxHeight = Math.Max(350, SystemParameters.WorkArea.Height - 32);
        this.resolve = resolve;
        Rows.ItemsSource = ServerDiagnosis.Initial();
        Endpoint.Text = address;
    }

    private async void Dialog_Loaded(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(Endpoint.Text)) Endpoint.Focus();
        else await CheckAsync();
    }

    private void Endpoint_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (Placeholder == null || Rows == null) return;
        Placeholder.Visibility = string.IsNullOrEmpty(Endpoint.Text) ? Visibility.Visible : Visibility.Collapsed;
        CopyButton.IsEnabled = false;
        CopyButton.Content = "复制诊断信息";
        CheckButton.Content = "开始检测";
        Summary.Text = "";
        Rows.ItemsSource = ServerDiagnosis.Initial();
        report = null;
    }

    private void Dialog_Closed(object? sender, EventArgs e) => checking?.Cancel();
    private async void Check_Click(object sender, RoutedEventArgs e) => await CheckAsync();

    internal async Task CheckAsync()
    {
        if (checking != null) return;
        using var run = new CancellationTokenSource();
        checking = run;
        CheckButton.IsEnabled = CopyButton.IsEnabled = false;
        Endpoint.IsReadOnly = true;
        CheckButton.Content = "检测中…";
        CopyButton.Content = "复制诊断信息";
        report = null;
        Summary.Text = "";
        Rows.ItemsSource = ServerDiagnosis.Initial();
        try
        {
            var address = WorkspaceProtocol.NormalizeAddress(Endpoint.Text);
            var context = resolve(address);
            Present(await ServerDiagnosis.RunAsync(address, context.Binding, context.Session, rows => Rows.ItemsSource = rows, run.Token));
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Summary.Foreground = (SolidColorBrush)FindResource("Failure");
            Summary.Text = ex.Message;
        }
        finally
        {
            checking = null;
            Endpoint.IsReadOnly = false;
            CheckButton.IsEnabled = true;
            CheckButton.Content = "重新检测";
        }
    }

    internal void Present(DiagnosisReport result)
    {
        report = result;
        CheckButton.Content = "重新检测";
        Rows.ItemsSource = result.Checks;
        Summary.Text = result.Summary;
        Summary.Foreground = (SolidColorBrush)FindResource(result.Failed ? "Failure" :
            result.Checks.Any(r => r.Result == CheckResult.Warning) ? "Ink" : "Success");
        CopyButton.IsEnabled = true;
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (report == null) return;
        try { System.Windows.Clipboard.SetText(report.CopyText); CopyButton.Content = "已复制"; }
        catch (Exception) { CopyButton.Content = "复制失败，请重试"; }
    }
}
