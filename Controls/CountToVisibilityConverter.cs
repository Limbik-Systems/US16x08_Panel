using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace US16x08_AbletonPanel.Controls;

/// <summary>Visible when the bound count is &gt; 0, otherwise Collapsed.</summary>
public sealed class CountToVisibilityConverter : IValueConverter
{
    public static readonly CountToVisibilityConverter Instance = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        int count = value is int i ? i : 0;
        return count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}
