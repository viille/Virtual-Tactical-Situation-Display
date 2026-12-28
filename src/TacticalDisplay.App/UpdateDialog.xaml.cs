using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App;

/// <summary>Offers a new version and shows the release notes of every version since the installed one.</summary>
public partial class UpdateDialog : Window
{
    private static readonly Brush HeadingBrush = Frozen(0x9A, 0xFA, 0xD7);
    private static readonly Brush TextBrush = Frozen(0xD9, 0xF2, 0xEC);
    private static readonly Brush CodeBrush = Frozen(0x78, 0xBE, 0xFF);
    private static readonly Brush VersionLineBrush = Frozen(0x35, 0x5A, 0x56);
    private static readonly FontFamily CodeFont = new("Consolas");

    public UpdateDialog(UpdateCheckResult result)
    {
        InitializeComponent();
        TitleText.Text = $"VTSD {result.LatestTag} is available";
        CurrentText.Text = $"You have v{result.CurrentVersion}. VTSD restarts to install the update.";
        foreach (var version in result.ReleaseNotes)
        {
            if (result.ReleaseNotes.Count > 1) NotesPanel.Children.Add(CreateVersionHeading(version.Tag, isFirst: NotesPanel.Children.Count == 0));
            var lines = ReleaseNotesText.Parse(version.Markdown);
            if (lines.Count == 0) lines = ReleaseNotesText.Parse("This version has no release notes.");
            foreach (var line in lines) NotesPanel.Children.Add(CreateLine(line));
        }

        Loaded += (_, _) => NotesScroll.Focus();
    }

    private static UIElement CreateVersionHeading(string tag, bool isFirst) => new Border
    {
        BorderBrush = VersionLineBrush,
        BorderThickness = new Thickness(0, 0, 0, 1),
        Margin = new Thickness(0, isFirst ? 4 : 24, 0, 4),
        Padding = new Thickness(0, 0, 0, 4),
        Child = new TextBlock { Text = tag, FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = TextBrush }
    };

    private static UIElement CreateLine(ReleaseNotesLine line)
    {
        var heading = line.Kind == ReleaseNotesLineKind.Heading;
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = heading ? HeadingBrush : TextBrush,
            FontSize = heading ? 15 : 13,
            FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal,
            Margin = heading ? new Thickness(0, 10, 0, 4) : new Thickness(0, 3, 0, 3)
        };
        foreach (var source in line.Runs)
        {
            var run = new Run(source.Text);
            if (source.IsBold) run.FontWeight = FontWeights.SemiBold;
            if (source.IsCode)
            {
                run.FontFamily = CodeFont;
                run.Foreground = CodeBrush;
            }

            text.Inlines.Add(run);
        }

        if (line.Kind != ReleaseNotesLineKind.Bullet) return text;
        var bullet = new TextBlock { Text = "\u2022", Width = 14, FontSize = 13, Foreground = HeadingBrush, Margin = new Thickness(0, 3, 0, 3) };
        DockPanel.SetDock(bullet, Dock.Left);
        return new DockPanel { Children = { bullet, text } };
    }

    private static SolidColorBrush Frozen(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private void OnUpdateClicked(object sender, RoutedEventArgs e) => DialogResult = true;
}
