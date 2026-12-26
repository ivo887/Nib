using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;

namespace Nib.App.Shell;

/// <summary>
/// One line of a game's graphics menu: ◄ value ►, with a dot for each choice. The arrows go round, and so do the left and right arrow
/// keys; the whole control is one Tab stop, which a screen reader reads as "Frame rate: 120 FPS".
/// </summary>
internal sealed class OptionStepper
{
    private const double ArrowSize = 30;
    private readonly string _name;
    private readonly IReadOnlyList<string> _choices;
    private readonly TextBlock _value;
    private readonly Button _back, _next;
    private readonly List<Rectangle> _dots = new();
    private readonly Brush _on, _off;
    private int _index;

    /// <summary>Raised when the choice changes, also from code.</summary>
    public event Action? Changed;
    public Border Element { get; }

    public OptionStepper(string name, IReadOnlyList<string> choices, int selected, bool dark)
    {
        (_name, _choices) = (name, choices);
        _on = DesignTokens.AccentBrush(dark);
        _off = DesignTokens.SubtleBorder(dark);
        _back = Arrow("\uE76B", dark, -1);
        _next = Arrow("\uE76C", dark, 1);
        _back.IsTabStop = false;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_back, name + ", previous choice");
        _value = new TextBlock { FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        DesignTokens.SetTabularNumbers(_value);
        var dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
        for (int i = 0; i < choices.Count; i++)
        {
            var dot = new Rectangle { Width = 14, Height = 3, RadiusX = 1.5, RadiusY = 1.5 };
            _dots.Add(dot);
            dots.Children.Add(dot);
        }
        var middle = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        middle.Children.Add(_value);
        middle.Children.Add(dots);

        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(_back);
        Grid.SetColumn(middle, 1); g.Children.Add(middle);
        Grid.SetColumn(_next, 2); g.Children.Add(_next);
        Element = new Border
        {
            Child = g, Width = 232, Height = 40, Padding = new Thickness(4, 0, 4, 0), CornerRadius = new CornerRadius(6), Tag = this,
            Background = DesignTokens.InputWell(dark), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        };
        Element.KeyDown += (_, e) =>
        {
            if (e.Key is not (VirtualKey.Left or VirtualKey.Right) || !IsEnabled) return;
            Step(e.Key == VirtualKey.Left ? -1 : 1);
            e.Handled = true;
        };
        _index = Math.Clamp(selected, 0, choices.Count - 1);
        Show();
    }

    /// <summary>An Off / On option.</summary>
    public OptionStepper(string name, bool on, bool dark) : this(name, new[] { "Off", "On" }, on ? 1 : 0, dark) { }

    public int SelectedIndex
    {
        get => _index;
        set
        {
            value = Math.Clamp(value, 0, _choices.Count - 1);
            if (value == _index) return;
            _index = value;
            Show();
            Changed?.Invoke();
        }
    }

    public bool IsOn { get => _index == 1; set => SelectedIndex = value ? 1 : 0; }

    public bool IsEnabled
    {
        get => _next.IsEnabled;
        set
        {
            _back.IsEnabled = _next.IsEnabled = value;
            Element.Opacity = value ? 1 : 0.45;
        }
    }

    private Button Arrow(string glyph, bool dark, int step)
    {
        var b = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 11 }, Width = ArrowSize, Height = ArrowSize, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center,
        };
        DesignTokens.ApplyGhostButtonResources(b, dark);
        b.Click += (_, _) => Step(step);
        return b;
    }

    private void Step(int by) => SelectedIndex = (_index + by + _choices.Count) % _choices.Count;

    private void Show()
    {
        _value.Text = _choices[_index];
        for (int i = 0; i < _dots.Count; i++) _dots[i].Fill = i == _index ? _on : _off;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_next, $"{_name}: {_choices[_index]}");
    }
}
