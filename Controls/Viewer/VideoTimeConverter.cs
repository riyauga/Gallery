using Microsoft.UI.Xaml.Data;

namespace Gallery.Controls.Viewer;

/// <summary>将进度滑杆的秒数转换为与播放栏一致的时间文本。</summary>
public sealed class VideoTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => Format(TimeSpan.FromSeconds((double)value));

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();

    internal static string Format(TimeSpan value)
    {
        if (value < TimeSpan.Zero) value = TimeSpan.Zero;
        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes}:{value.Seconds:00}";
    }
}
