using System.ComponentModel;
using Microsoft.UI.Xaml.Media;
using Nib.App.Ink;
using Nib.Core.Model;

namespace Nib.App.Shell;

/// <summary>A section tab (<see cref="SectionTabs"/>).</summary>
public sealed class SectionItem : INotifyPropertyChanged
{
    private SectionInfo _info;
    private SolidColorBrush _colorBrush;

    public SectionItem(SectionInfo info)
    {
        _info = info;
        _colorBrush = new SolidColorBrush(Colors2D.From(info.Color));
    }

    public SectionInfo Info
    {
        get => _info;
        set
        {
            uint oldColor = _info.Color;
            _info = value;
            if (oldColor != value.Color) _colorBrush = new SolidColorBrush(Colors2D.From(value.Color));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }
    public long Id => _info.Id;
    public string Name => _info.Name;
    public SolidColorBrush ColorBrush => _colorBrush;
    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => Name;
}
