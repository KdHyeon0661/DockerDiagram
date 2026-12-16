using System.Windows;

namespace DockerDiagram.Views;

public partial class ProjectPasswordDialog : Window
{
    private readonly bool _exporting;

    public ProjectPasswordDialog(bool exporting)
    {
        InitializeComponent();
        _exporting = exporting;
        Title = exporting ? "암호화 프로젝트 내보내기" : "암호화 프로젝트 가져오기";
        DialogHeading.Text = Title;
        ConfirmButton.Content = exporting ? "내보내기" : "가져오기";
        Confirmation.Visibility = exporting ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => PasswordInput.Focus();
    }

    internal string? ProjectPassword { get; private set; }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        string password = PasswordInput.Password;
        if (string.IsNullOrEmpty(password))
        {
            ValidationMessage.Text = "비밀번호를 입력해 주세요.";
            PasswordInput.Focus();
            return;
        }

        if (_exporting && password != ConfirmationInput.Password)
        {
            ValidationMessage.Text = "비밀번호가 일치하지 않습니다.";
            ConfirmationInput.Focus();
            return;
        }

        ProjectPassword = password;
        PasswordInput.Clear();
        ConfirmationInput.Clear();
        DialogResult = true;
    }
}
