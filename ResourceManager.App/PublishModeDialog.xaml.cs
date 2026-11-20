using System.Windows;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class PublishModeDialog : Window
{
    public PublishMode SelectedMode => CopyOption.IsChecked == true ? PublishMode.Copy : PublishMode.Reference;
    public string? SelectedRecipient => (RecipientBox.SelectedItem as ChatConversationRow)?.PeerId;

    public PublishModeDialog(string resourceName, IReadOnlyList<ChatConversationRow>? recipients = null)
    {
        InitializeComponent();
        ResourceNameText.Text = resourceName;
        if (recipients is null) return;
        Title = "递交到 ResourceManager 聊天";
        Height += 70;
        RecipientPanel.Visibility = Visibility.Visible;
        RecipientBox.ItemsSource = recipients;
        ConfirmButton.Content = "确认发送";
        ConfirmButton.IsEnabled = false;
    }

    private void RecipientBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        ConfirmButton.IsEnabled = SelectedRecipient is not null;

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
