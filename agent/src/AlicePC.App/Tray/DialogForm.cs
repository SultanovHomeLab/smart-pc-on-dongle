using System.Drawing;
using System.Windows.Forms;

namespace AlicePC.Tray;

internal sealed record DialogChoice(string Text, bool Primary = false, bool Cancel = false);

/// <summary>
/// Small custom dialog with fully localized button captions (native MessageBox buttons follow the OS
/// language and would ignore the in-app RU/EN selection).
/// </summary>
internal static class DialogForm
{
    public static int Show(IWin32Window? owner, string title, string text, IReadOnlyList<DialogChoice> choices, int defaultIndex = -1)
    {
        using var form = new Form
        {
            Text = title,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = owner != null ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen,
            ShowInTaskbar = false,
            MinimizeBox = false,
            MaximizeBox = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            AutoScaleMode = AutoScaleMode.Font,
            Font = UiTheme.Font,
            BackColor = Color.White,
            Icon = TrayIcons.App,
        };

        var root = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Padding = new Padding(18, 16, 18, 14),
            BackColor = Color.White,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var label = new Label
        {
            Text = text,
            AutoSize = true,
            MaximumSize = new Size(460, 0),
            Margin = new Padding(0, 0, 0, 16),
            ForeColor = UiTheme.Text,
        };

        var panel = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0),
            BackColor = Color.White,
        };

        var buttons = new List<Button>();
        for (var i = 0; i < choices.Count; i++)
        {
            var choice = choices[i];
            var button = new Button
            {
                Text = choice.Text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(92, 32),
                Padding = new Padding(10, 3, 10, 3),
                Margin = new Padding(8, 0, 0, 0),
                FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                TabStop = true,
            };
            if (choice.Primary)
            {
                button.BackColor = UiTheme.Accent;
                button.ForeColor = Color.White;
                button.FlatAppearance.BorderSize = 0;
                button.FlatAppearance.MouseOverBackColor = UiTheme.AccentDark;
            }
            else
            {
                button.BackColor = Color.White;
                button.ForeColor = UiTheme.Text;
                button.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
                button.FlatAppearance.BorderSize = 1;
                button.FlatAppearance.MouseOverBackColor = Color.FromArgb(243, 244, 246);
            }

            var index = i;
            button.Click += (_, _) =>
            {
                form.Tag = index;
                form.DialogResult = DialogResult.OK;
                form.Close();
            };
            buttons.Add(button);
            panel.Controls.Add(button);
        }

        root.Controls.Add(label, 0, 0);
        root.Controls.Add(panel, 0, 1);
        form.Controls.Add(root);

        var chosenDefault = defaultIndex;
        if (chosenDefault < 0 || chosenDefault >= choices.Count)
        {
            chosenDefault = 0;
            for (var i = 0; i < choices.Count; i++)
            {
                if (choices[i].Primary)
                {
                    chosenDefault = i;
                    break;
                }
            }
        }

        if (chosenDefault >= 0 && chosenDefault < buttons.Count)
        {
            form.AcceptButton = buttons[chosenDefault];
        }

        for (var i = 0; i < choices.Count; i++)
        {
            if (choices[i].Cancel)
            {
                form.CancelButton = buttons[i];
                break;
            }
        }

        form.ShowDialog(owner);
        return form.Tag is int result ? result : -1;
    }

    public static void ShowMessage(IWin32Window? owner, string title, string text, string okText)
    {
        Show(owner, title, text, new[] { new DialogChoice(okText, Primary: true, Cancel: true) });
    }

    /// <summary>Returns true when the confirm button was chosen. Default focus is Cancel unless defaultConfirm.</summary>
    public static bool Ask(IWin32Window? owner, string title, string text, string confirmText, string cancelText, bool defaultConfirm = false)
    {
        var index = Show(
            owner,
            title,
            text,
            new[] { new DialogChoice(confirmText, Primary: true), new DialogChoice(cancelText, Cancel: true) },
            defaultIndex: defaultConfirm ? 0 : 1);
        return index == 0;
    }
}

internal static class UiTheme
{
    public static readonly Color Accent = Color.FromArgb(37, 99, 235);
    public static readonly Color AccentDark = Color.FromArgb(29, 78, 216);
    public static readonly Color AccentSoft = Color.FromArgb(226, 238, 255);
    public static readonly Color Text = Color.FromArgb(17, 24, 39);
    public static readonly Color Muted = Color.FromArgb(107, 114, 128);
    public static readonly Color Border = Color.FromArgb(226, 232, 240);
    public static readonly Color Good = Color.FromArgb(22, 163, 74);
    public static readonly Color Bad = Color.FromArgb(220, 38, 38);
    public static readonly Color Warn = Color.FromArgb(217, 119, 6);

    public static Font Font => new("Segoe UI", 9.75f);
    public static Font FontBold => new("Segoe UI", 9.75f, FontStyle.Bold);
    public static Font FontSmall => new("Segoe UI", 8.75f);
    public static Font FontTitle => new("Segoe UI", 14f, FontStyle.Bold);
    public static Font FontSection => new("Segoe UI", 11f, FontStyle.Bold);
}

internal static class TrayIcons
{
    public static Icon App => Load("alicepc.ico");

    public static Icon Load(string logicalName)
    {
        try
        {
            using var stream = typeof(TrayIcons).Assembly.GetManifestResourceStream(logicalName);
            if (stream != null)
            {
                return new Icon(stream);
            }
        }
        catch
        {
            // fall through
        }

        return SystemIcons.Application;
    }
}
