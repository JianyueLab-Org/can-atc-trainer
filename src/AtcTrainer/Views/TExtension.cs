using System.ComponentModel;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace AtcTrainer.Views;

/// <summary>XAML 里的可切换文字：{views:T '…'}。绑定是弱引用，窗口关掉后不会留住。</summary>
public sealed class TExtension(string text)
{
    public object ProvideValue() => new Binding(nameof(LanguageSource.English)) { Source = LanguageSource.Instance, Mode = BindingMode.OneWay, Converter = new Lookup(text) };

    private sealed class Lookup(string text) : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => L.Short(text);
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}

public sealed class LanguageSource : INotifyPropertyChanged
{
    public static readonly LanguageSource Instance = new();
    private LanguageSource() => L.Changed += () => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(English)));
    public bool English => L.English;
    public event PropertyChangedEventHandler? PropertyChanged;
}
