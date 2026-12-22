using System.Windows;

namespace ResourceManager.App;

public partial class MainWindow
{
    private HelpWindow? helpWindow;
    internal Action<string> AiSetupClipboard { get; set; } = System.Windows.Clipboard.SetText;
    private int aiCopySequence;

    private async void CopyAiSetup_Click(object sender, RoutedEventArgs e)
    {
        var sequence = ++aiCopySequence;
        try
        {
            AiSetupClipboard(HelpWindow.CreateAiSetupPrompt());
            AiSetupIcon.Text = "\uE73E";
            AiSetupLabel.Text = "已复制，粘贴给 AI";
            SetStatus("已复制接入提示词。请粘贴到本机 AI 对话中，让它配置并验证资源管理器 MCP。");
        }
        catch (Exception ex)
        {
            AppLog.Write("复制 AI 接入提示词失败", ex);
            AiSetupIcon.Text = "\uE7BA";
            AiSetupLabel.Text = "复制失败，请重试";
            SetStatus("复制失败，请重试，或到「帮助 → MCP 与 AI」中手动复制。");
        }
        await Task.Delay(TimeSpan.FromSeconds(3));
        if (sequence != aiCopySequence || exiting) return;
        AiSetupIcon.Text = "\uE8C8";
        AiSetupLabel.Text = "复制 AI 接入提示词";
    }

    private void Help_Click(object sender, RoutedEventArgs e)
    {
        if (helpWindow is not null)
        {
            helpWindow.Activate();
            return;
        }

        var window = new HelpWindow { Owner = this, Icon = Icon };
        helpWindow = window;
        window.Closed += (_, _) => helpWindow = null;
        window.Show();
    }
}
