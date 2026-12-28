using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LivePhotoBox.Controls;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace LivePhotoBox.Services;

/// <summary>
/// Markdig-powered native Avalonia Markdown renderer (zero WebView2 dependency).
/// Renders headings, paragraphs, bold/italic, inline code, fenced code blocks, lists,
/// blockquotes, horizontal rules, tables, and clickable links directly into themed Avalonia controls.
/// </summary>
public static class MarkdownRenderService
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .UseEmojiAndSmiley()
        .UseSoftlineBreakAsHardlineBreak()
        .Build();

    public static string RenderToHtml(string markdown)
    {
        return string.IsNullOrWhiteSpace(markdown)
            ? string.Empty
            : Markdown.ToHtml(markdown, Pipeline);
    }

    public static Control RenderToControl(string markdown, string? baseUrl = null)
    {
        var panel = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(2, 4, 10, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        if (string.IsNullOrWhiteSpace(markdown))
        {
            var emptyText = new TextBlock
            {
                Text = LocalizationService.Instance.IsChineseUi ? "（暂无内容）" : "(No content)",
                FontSize = LpbTypography.Body,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 24)
            };
            BindResourceBrush(emptyText, TextBlock.ForegroundProperty, "LpbText3Brush");
            panel.Children.Add(emptyText);
        }
        else
        {
            MarkdownDocument doc = Markdown.Parse(markdown, Pipeline);
            bool lastHadBottomRule = false;
            foreach (Block block in doc)
            {
                if (block is ThematicBreakBlock && lastHadBottomRule)
                    continue;

                Control? ctrl = RenderBlock(block, baseUrl);
                if (ctrl != null)
                {
                    panel.Children.Add(ctrl);
                    lastHadBottomRule = block is ThematicBreakBlock ||
                                        (block is HeadingBlock hb && hb.Level <= 2);
                }
            }
        }

        return new ScrollViewer
        {
            Content = panel,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
    }

    private static Control? RenderBlock(Block block, string? baseUrl)
    {
        return block switch
        {
            HeadingBlock heading => RenderHeading(heading, baseUrl),
            ParagraphBlock paragraph => RenderParagraph(paragraph, baseUrl),
            FencedCodeBlock fenced => RenderCodeBlock(fenced.Lines.ToString()),
            CodeBlock code => RenderCodeBlock(code.Lines.ToString()),
            QuoteBlock quote => RenderQuote(quote, baseUrl),
            ListBlock list => RenderList(list, baseUrl),
            ThematicBreakBlock => CreateDivider(new Thickness(0, 6)),
            Table table => RenderTable(table, baseUrl),
            _ => null
        };
    }

    private static Control RenderHeading(HeadingBlock heading, string? baseUrl)
    {
        double fontSize = heading.Level switch
        {
            1 => LpbTypography.ArticleTitle,
            2 => LpbTypography.SectionTitle,
            _ => LpbTypography.Reading
        };

        var tb = CreateRichTextBlock(heading.Inline, baseUrl, fontSize, FontWeight.SemiBold);
        if (heading.Level <= 2)
        {
            var stack = new StackPanel { Spacing = 5, Margin = new Thickness(0, 8, 0, 2) };
            stack.Children.Add(tb);
            stack.Children.Add(CreateDivider(default));
            return stack;
        }

        tb.Margin = new Thickness(0, 4, 0, 0);
        return tb;
    }

    private static Control RenderParagraph(ParagraphBlock paragraph, string? baseUrl)
    {
        return CreateRichTextBlock(paragraph.Inline, baseUrl, LpbTypography.Reading, FontWeight.Normal);
    }

    private static Control RenderCodeBlock(string codeText)
    {
        var codeTb = new SelectableTextBlock
        {
            Text = codeText.TrimEnd('\r', '\n'),
            FontFamily = LpbTypography.MonospaceFontFamily,
            FontSize = LpbTypography.Compact,
            LineHeight = 20
        };
        BindResourceBrush(codeTb, TextBlock.ForegroundProperty, "LpbTextBrush");

        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(12, 9),
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = codeTb
            }
        };
        BindResourceBrush(border, Border.BackgroundProperty, "LpbSurfaceBrush");
        BindResourceBrush(border, Border.BorderBrushProperty, "LpbBorderBrush");
        return border;
    }

    private static Control RenderQuote(QuoteBlock quote, string? baseUrl)
    {
        var inner = new StackPanel { Spacing = 4 };
        foreach (Block child in quote)
        {
            if (RenderBlock(child, baseUrl) is { } ctrl)
                inner.Children.Add(ctrl);
        }

        var border = new Border
        {
            BorderThickness = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(0, 4, 4, 0),
            Padding = new Thickness(12, 7),
            Child = inner
        };
        BindResourceBrush(border, Border.BorderBrushProperty, "LpbAccentBrush");
        BindResourceBrush(border, Border.BackgroundProperty, "LpbSurfaceBrush");
        return border;
    }

    private static Control RenderList(ListBlock list, string? baseUrl)
    {
        var stack = new StackPanel { Spacing = 4, Margin = new Thickness(4, 0, 0, 0) };
        int index = 1;
        if (list.IsOrdered && int.TryParse(list.OrderedStart, out int start))
            index = start;

        foreach (Block itemObj in list)
        {
            if (itemObj is not ListItemBlock item)
                continue;

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 8
            };

            string bullet = list.IsOrdered ? $"{index++}." : "•";
            var bulletText = new TextBlock
            {
                Text = bullet,
                Classes = { "lpb-reading" },
                VerticalAlignment = VerticalAlignment.Top,
                MinWidth = list.IsOrdered ? 20 : 12
            };
            BindResourceBrush(bulletText, TextBlock.ForegroundProperty, "LpbText2Brush");
            Grid.SetColumn(bulletText, 0);
            row.Children.Add(bulletText);

            var contentStack = new StackPanel { Spacing = 4 };
            foreach (Block sub in item)
            {
                if (RenderBlock(sub, baseUrl) is { } subCtrl)
                    contentStack.Children.Add(subCtrl);
            }
            Grid.SetColumn(contentStack, 1);
            row.Children.Add(contentStack);

            stack.Children.Add(row);
        }

        return stack;
    }

    private static Control RenderTable(Table table, string? baseUrl)
    {
        var rows = table.OfType<TableRow>().ToList();
        if (rows.Count == 0)
            return new Border();

        int colCount = rows.Max(r => r.Count);
        var grid = new Grid();
        bool useWideScroll = colCount >= 4;
        for (int c = 0; c < colCount; c++)
        {
            grid.ColumnDefinitions.Add(useWideScroll
                ? new ColumnDefinition(GridLength.Star) { MinWidth = 110 }
                : new ColumnDefinition(GridLength.Star));
        }
        for (int r = 0; r < rows.Count; r++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            for (int c = 0; c < row.Count && c < colCount; c++)
            {
                if (row[c] is not TableCell cell) continue;

                var cellStack = new StackPanel { Spacing = 2 };
                foreach (Block b in cell)
                {
                    if (RenderBlock(b, baseUrl) is { } ctrl)
                        cellStack.Children.Add(ctrl);
                }

                var cellBorder = new Border
                {
                    BorderThickness = new Thickness(c == 0 ? 0 : 1, r == 0 ? 0 : 1, 0, 0),
                    Padding = new Thickness(9, 6),
                    Child = cellStack
                };
                BindResourceBrush(cellBorder, Border.BorderBrushProperty, "LpbBorderBrush");
                if (row.IsHeader)
                    BindResourceBrush(cellBorder, Border.BackgroundProperty, "LpbSurfaceBrush");
                else
                    cellBorder.Background = Brushes.Transparent;

                Grid.SetRow(cellBorder, r);
                Grid.SetColumn(cellBorder, c);
                grid.Children.Add(cellBorder);
            }
        }

        Control tableContent = useWideScroll
            ? new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = grid
            }
            : grid;

        var tableFrame = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Child = tableContent
        };
        BindResourceBrush(tableFrame, Border.BorderBrushProperty, "LpbBorderBrush");
        return tableFrame;
    }

    private static SelectableTextBlock CreateRichTextBlock(ContainerInline? inline, string? baseUrl, double fontSize, FontWeight weight)
    {
        var tb = new SelectableTextBlock
        {
            FontWeight = weight,
            TextWrapping = TextWrapping.Wrap
        };
        tb.Classes.Add("lpb-reading");
        if (weight == FontWeight.SemiBold)
        {
            tb.FontSize = fontSize;
            tb.LineHeight = Math.Round(fontSize * 1.35);
        }
        BindResourceBrush(tb, TextBlock.ForegroundProperty, "LpbTextBrush");

        if (inline != null && tb.Inlines != null)
            AppendInlines(tb.Inlines, inline, baseUrl, weight, FontStyle.Normal, null);

        return tb;
    }

    private static void AppendInlines(
        InlineCollection target,
        ContainerInline container,
        string? baseUrl,
        FontWeight weight,
        FontStyle style,
        TextDecorationCollection? decorations)
    {
        for (Markdig.Syntax.Inlines.Inline? current = container.FirstChild; current != null; current = current.NextSibling)
        {
            switch (current)
            {
                case LiteralInline lit:
                    target.Add(new Run(lit.Content.ToString())
                    {
                        FontWeight = weight,
                        FontStyle = style,
                        TextDecorations = decorations
                    });
                    break;

                case LineBreakInline:
                    target.Add(new LineBreak());
                    break;

                case CodeInline code:
                    target.Add(new Run($" {code.Content} ")
                    {
                        FontFamily = LpbTypography.MonospaceFontFamily,
                        Background = GetBrush("LpbSurfaceAltBrush", Brushes.Transparent),
                        FontSize = LpbTypography.Compact,
                        TextDecorations = decorations
                    });
                    break;

                case EmphasisInline em:
                    if (em.DelimiterChar == '~')
                    {
                        AppendInlines(target, em, baseUrl, weight, style, TextDecorations.Strikethrough);
                    }
                    else
                    {
                        FontWeight nextW = em.DelimiterCount >= 2 ? FontWeight.SemiBold : weight;
                        FontStyle nextS = em.DelimiterCount is 1 or 3 ? FontStyle.Italic : style;
                        AppendInlines(target, em, baseUrl, nextW, nextS, decorations);
                    }
                    break;

                case LinkInline link:
                    string linkText = ExtractPlainText(link);
                    if (string.IsNullOrEmpty(linkText))
                        linkText = link.Url ?? string.Empty;

                    string? resolvedUrl = ResolveUrl(link.Url, baseUrl);
                    if (!string.IsNullOrEmpty(resolvedUrl))
                    {
                        var linkBtn = new Button
                        {
                            Classes = { "lpb-btn-text", "accent" },
                            Content = new TextBlock
                            {
                                Text = linkText,
                                TextDecorations = TextDecorations.Underline,
                                Classes = { "lpb-reading" }
                            },
                            Padding = new Thickness(0),
                            MinHeight = 0,
                            VerticalAlignment = VerticalAlignment.Bottom
                        };
                        string captured = resolvedUrl;
                        linkBtn.Click += (_, _) => _ = FilePickerService.Instance.OpenUriAsync(captured);
                        target.Add(new InlineUIContainer(linkBtn));
                    }
                    else
                    {
                        target.Add(new Run(linkText) { TextDecorations = decorations });
                    }
                    break;

                case ContainerInline nested:
                    AppendInlines(target, nested, baseUrl, weight, style, decorations);
                    break;
            }
        }
    }

    private static string ExtractPlainText(ContainerInline container)
    {
        var sb = new StringBuilder();
        for (Markdig.Syntax.Inlines.Inline? cur = container.FirstChild; cur != null; cur = cur.NextSibling)
        {
            if (cur is LiteralInline lit)
                sb.Append(lit.Content.ToString());
            else if (cur is CodeInline code)
                sb.Append(code.Content);
            else if (cur is ContainerInline child)
                sb.Append(ExtractPlainText(child));
        }
        return sb.ToString();
    }

    private static string? ResolveUrl(string? raw, string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return raw;

        if (!string.IsNullOrWhiteSpace(baseUrl) &&
            Uri.TryCreate(new Uri(baseUrl), raw, out Uri? combined) &&
            combined.Scheme is "http" or "https")
            return combined.ToString();

        return null;
    }

    private static Border CreateDivider(Thickness margin)
    {
        var divider = new Border
        {
            Height = 1,
            Margin = margin
        };
        BindResourceBrush(divider, Border.BackgroundProperty, "LpbDividerBrush");
        return divider;
    }

    private static void BindResourceBrush(StyledElement target, AvaloniaProperty property, string resourceKey)
    {
        target.Bind(property, target.GetResourceObservable(resourceKey));
    }

    private static IBrush GetBrush(string resourceKey, IBrush fallback)
    {
        if (Application.Current != null &&
            Application.Current.TryGetResource(resourceKey, Application.Current.ActualThemeVariant, out object? res) &&
            res is IBrush brush)
        {
            return brush;
        }
        return fallback;
    }
}
