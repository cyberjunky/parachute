using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Pbs.Core.Updates;

namespace Pbs.App.Helpers;

/// <summary>Shows changelog sections in a dialog. Handles the Markdown that CHANGELOG.md uses: headings, lists, bold, italic, code and links.</summary>
public static partial class ReleaseNotes
{
    public static FrameworkElement Create(IReadOnlyList<ChangelogEntry> entries)
    {
        var text = new RichTextBlock { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 16, 0) };
        foreach (var entry in entries)
        {
            var heading = new Paragraph { Margin = new Thickness(0, text.Blocks.Count == 0 ? 0 : 24, 0, 0) };
            heading.Inlines.Add(new Run { Text = entry.Version.ToString(), FontSize = 18, FontWeight = FontWeights.SemiBold });
            if (entry.Date.Length > 0)
                heading.Inlines.Add(new Run { Text = "   " + entry.Date, FontSize = 12, Foreground = Ui.Res("TextFillColorSecondaryBrush") });
            text.Blocks.Add(heading);

            foreach (string line in entry.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var paragraph = new Paragraph { Margin = new Thickness(0, 8, 0, 0) };
                if (line.StartsWith('#'))
                {
                    paragraph.Margin = new Thickness(0, 12, 0, 0);
                    paragraph.Inlines.Add(new Run { Text = line.TrimStart('#', ' '), FontWeight = FontWeights.SemiBold });
                }
                else if (line.StartsWith("- "))
                {
                    paragraph.Margin = new Thickness(16, 6, 0, 0);
                    paragraph.TextIndent = -12;
                    paragraph.Inlines.Add(new Run { Text = "•  " });
                    AddInlines(paragraph, line[2..]);
                }
                else AddInlines(paragraph, line);
                text.Blocks.Add(paragraph);
            }
        }
        return new ScrollViewer { Content = text, MaxHeight = 420, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    private static void AddInlines(Paragraph paragraph, string markdown)
    {
        int at = 0;
        foreach (Match m in Markup().Matches(markdown))
        {
            if (m.Index > at) paragraph.Inlines.Add(new Run { Text = markdown[at..m.Index] });
            at = m.Index + m.Length;
            if (m.Groups["code"].Success)
                paragraph.Inlines.Add(new Run { Text = m.Groups["code"].Value, FontFamily = new FontFamily("Consolas") });
            else if (m.Groups["bold"].Success)
                paragraph.Inlines.Add(new Run { Text = m.Groups["bold"].Value, FontWeight = FontWeights.SemiBold });
            else if (m.Groups["italic"].Success)
                paragraph.Inlines.Add(new Run { Text = m.Groups["italic"].Value, FontStyle = Windows.UI.Text.FontStyle.Italic });
            else if (Uri.TryCreate(m.Groups["url"].Value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            {
                var link = new Hyperlink { NavigateUri = uri };
                link.Inlines.Add(new Run { Text = m.Groups["link"].Value });
                paragraph.Inlines.Add(link);
            }
            else paragraph.Inlines.Add(new Run { Text = m.Groups["link"].Value });
        }
        if (at < markdown.Length) paragraph.Inlines.Add(new Run { Text = markdown[at..] });
    }

    [GeneratedRegex(@"`(?<code>[^`]+)`|\*\*(?<bold>.+?)\*\*|\*(?<italic>[^*\s][^*]*)\*|\[(?<link>[^\]]+)\]\((?<url>[^)]+)\)")]
    private static partial Regex Markup();
}
