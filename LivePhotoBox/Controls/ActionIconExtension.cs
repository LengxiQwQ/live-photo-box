using System;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace LivePhotoBox.Controls;

/// <summary>为文字按钮添加前置图标，保留原有 Content 的本地化、状态绑定和无障碍名称。</summary>
public sealed class ActionIconExtension : MarkupExtension
{
    public Symbol Symbol { get; set; }
    public double Spacing { get; set; } = 6;

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new FuncDataTemplate<string>((label, _) =>
        {
            var text = new TextBlock
            {
                Text = label,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(text, 1);
            return new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = Spacing,
                Children =
                {
                    new SymbolIcon { Symbol = Symbol, FontSize = 13, VerticalAlignment = VerticalAlignment.Center },
                    text
                }
            };
        });
}
