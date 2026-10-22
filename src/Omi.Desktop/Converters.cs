using System;
using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Omi.Shell;

namespace Omi.Desktop;

/// <summary>true → Visible, false → Collapsed. Parameter "invert" flips it.</summary>
public sealed class BoolToVisibility : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is true;
        if (parameter is "invert")
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>null or empty text → Collapsed, otherwise Visible. Parameter "invert" flips it.</summary>
public sealed class PresentToVisibility : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var present = value switch
        {
            null => false,
            string text => text.Length > 0,
            ICollection collection => collection.Count > 0,
            int count => count > 0,
            _ => true,
        };
        if (parameter is "invert")
        {
            present = !present;
        }

        return present ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>true (right-to-left text) → RightToLeft flow, false → LeftToRight.</summary>
public sealed class RtlToFlowDirection : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>A nullable number to a ProgressBar value (null → 0).</summary>
public sealed class NumberOrZero : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value switch
        {
            int number => (double)number,
            double number => number,
            _ => 0d,
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>A ProgressBar with no real percentage is indeterminate: it never shows an invented number.</summary>
public sealed class NullToIndeterminate : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>A file path to an image that is read once and not kept open, so the file can still be moved or deleted.</summary>
public sealed class PathToImage : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string path || path.Length == 0 || !System.IO.File.Exists(path))
        {
            return null;
        }

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception failure) when (failure is System.IO.IOException or NotSupportedException or UriFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>A full path to its file name, for attachment chips.</summary>
public sealed class FileNameOnly : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string path ? System.IO.Path.GetFileName(path) : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>An approval card state to an accent brush key.</summary>
public sealed class ApprovalStateToBrush : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var key = value?.ToString() switch
        {
            "Approved" => "OkBrush",
            "Denied" => "DangerBrush",
            "Expired" => "DimBrush",
            _ => "WarnBrush",
        };
        return System.Windows.Application.Current.TryFindResource(key) ?? Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Maps the AI/Telegram state names to a dot color.</summary>
public sealed class StateToDotBrush : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var key = value?.ToString() switch
        {
            "Available" or "Connected" => "OkBrush",
            "Degraded" or "Connecting" => "WarnBrush",
            "Unavailable" or "Disconnected" => "DangerBrush",
            _ => "DimBrush",
        };
        return System.Windows.Application.Current.TryFindResource(key) ?? Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>A number times the converter parameter (for example 0.3). It lets a panel take a share of the window height.</summary>
public sealed class FractionOf : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double total && double.TryParse(parameter as string, NumberStyles.Float, CultureInfo.InvariantCulture, out var share) ? total * share : double.PositiveInfinity;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>The runtime's core state to its own accent colour, so every part of the shell agrees on one colour family.</summary>
public sealed class CoreStateToBrush : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var state = value is CoreVisualState visual ? visual : CoreVisualState.Idle;
        var color = OmiCoreControl.AccentOf(state);
        if (parameter is string text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var alpha))
        {
            return new SolidColorBrush(
                Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), color.R, color.G, color.B));
        }

        return new SolidColorBrush(color);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>
/// The ink of a state indicator: the runtime's colour when that state is the current one, a dim grey when it is not. The
/// converter takes the state and whether it is the current one, so an indicator can never claim to be active on its own.
/// </summary>
public sealed class ActiveStateInk : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var state = values.Length > 0 && values[0] is CoreVisualState visual ? visual : CoreVisualState.Idle;
        var active = values.Length > 1 && values[1] is true;
        if (!active)
        {
            return System.Windows.Application.Current?.TryFindResource("DimBrush") ?? Brushes.Gray;
        }

        var color = OmiCoreControl.AccentOf(state);
        if (parameter is string text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var alpha))
        {
            return new SolidColorBrush(
                Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), color.R, color.G, color.B));
        }

        return new SolidColorBrush(color);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}