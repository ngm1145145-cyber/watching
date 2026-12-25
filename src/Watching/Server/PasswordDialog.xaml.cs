using System.Windows;
using System.Windows.Input;
using Watching.Common;
using PasswordBox = System.Windows.Controls.PasswordBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Key = System.Windows.Input.Key;

namespace Watching.Server;

public enum PasswordDialogMode
{
    /// <summary>校验已有密码。</summary>
    Verify,
    /// <summary>设置新密码（输入两次）。</summary>
    Create,
    /// <summary>修改密码（先验旧、再输两次新）。</summary>
    Change
}

public partial class PasswordDialog : Window
{
    private readonly PasswordDialogMode _mode;

    public string Password { get; private set; }

    public PasswordDialog(PasswordDialogMode mode, string title = null)
    {
        InitializeComponent();
        _mode = mode;
        Title = "Watching - " + (title ?? "密码");

        switch (mode)
        {
            case PasswordDialogMode.Verify:
                TitleText.Text = title ?? "输入密码";
                HintText.Text = "需要验证密码。";
                NewLabel.Visibility = Visibility.Collapsed;
                Box2.Visibility = Visibility.Collapsed;
                break;

            case PasswordDialogMode.Create:
                TitleText.Text = "设置密码";
                HintText.Text = "请设置一个密码。设置后，每次进入设置或开启远程控制都需要输入它。";
                NewLabel.Text = "密码";
                NewLabel.Visibility = Visibility.Visible;
                Box2.Visibility = Visibility.Visible;
                break;

            default:
                TitleText.Text = "修改密码";
                HintText.Text = "先输入当前密码，再输入两遍新密码。";
                OldLabel.Visibility = Visibility.Visible;
                OldBox.Visibility = Visibility.Visible;
                NewLabel.Text = "新密码";
                NewLabel.Visibility = Visibility.Visible;
                Box2.Visibility = Visibility.Visible;
                break;
        }

        Loaded += (_, _) =>
        {
            if (OldBox.Visibility == Visibility.Visible) OldBox.Focus();
            else Box1.Focus();
        };
    }

    private void Box1_KeyDown(object sender, KeyEventArgs e)
    { using (Watching.Common.Trace.Enter("PasswordDialog.Box1_KeyDown")) {
        if (e.Key == Key.Enter) Ok_Click(sender, e);
        else if (e.Key == Key.Escape) Cancel_Click(sender, e);
    } }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("PasswordDialog.Cancel_Click")) {
        DialogResult = false;
        Close();
    } }

    private void Ok_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("PasswordDialog.Ok_Click")) {
        ErrorText.Text = "";

        if (_mode == PasswordDialogMode.Verify)
        {
            if (!PasswordGate.Verify(Box1.Password))
            {
                ErrorText.Text = "密码不正确，请重试。";
                Box1.SelectAll();
                Box1.Focus();
                return;
            }
            Password = Box1.Password;
            DialogResult = true;
            Close();
            return;
        }

        if (_mode == PasswordDialogMode.Change && !PasswordGate.Verify(OldBox.Password))
        {
            ErrorText.Text = "当前密码不正确。";
            OldBox.SelectAll();
            OldBox.Focus();
            return;
        }

        if (Box1.Password.Length < 4)
        {
            ErrorText.Text = "密码至少 4 位。";
            Box1.Focus();
            return;
        }

        if (Box1.Password != Box2.Password)
        {
            ErrorText.Text = "两次输入的密码不一致。";
            Box2.SelectAll();
            Box2.Focus();
            return;
        }

        Password = Box1.Password;
        DialogResult = true;
        Close();
    } }
}

// TracePatch:done
