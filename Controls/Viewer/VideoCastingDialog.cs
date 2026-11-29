using System.Collections.ObjectModel;
using Gallery.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Devices.Enumeration;
using Windows.Media.Casting;

namespace Gallery.Controls.Viewer;

/// <summary>两个播放入口共用的投屏设备选择，设备发现随弹窗关闭停止。</summary>
internal static class VideoCastingDialog
{
    internal static async Task<CastingDevice?> ShowAsync(XamlRoot root)
    {
        if (DialogService.IsShowing) return null;
        var devices = new ObservableCollection<DeviceInformation>();
        var list = new ListView { ItemsSource = devices, DisplayMemberPath = "Name", SelectionMode = ListViewSelectionMode.Single };
        var status = new TextBlock { Text = "正在查找投屏设备…", TextWrapping = TextWrapping.Wrap };
        var body = new Grid { MinWidth = 240, MaxWidth = Math.Max(240, Math.Min(400, root.Size.Width - 120)), RowSpacing = 12 };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var scroll = new ScrollViewer
        {
            Content = list, MaxHeight = Math.Max(120, Math.Min(320, root.Size.Height - 240)),
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 16, 0),
        };
        var bar = new Gallery.Controls.ContinuousScrollBar { Step = 0, HorizontalAlignment = HorizontalAlignment.Right };
        var host = new Grid { Children = { scroll, bar } };
        Grid.SetRow(host, 1);
        body.Children.Add(status);
        body.Children.Add(host);
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = "投放到设备", Content = body,
            PrimaryButtonText = "连接", CloseButtonText = "取消", IsPrimaryButtonEnabled = false,
            DefaultButton = ContentDialogButton.Primary,
        };
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is DeviceInformation;
        var watcher = DeviceInformation.CreateWatcher(CastingDevice.GetDeviceSelector(CastingPlaybackTypes.Video));
        bool active = true, completed = false;
        void UpdateStatus() => status.Text = devices.Count > 0 ? "选择投屏设备" : completed ? "未找到可用的投屏设备" : "正在查找投屏设备…";
        watcher.Added += (_, device) => dialog.DispatcherQueue.TryEnqueue(() =>
        {
            if (!active) return;
            devices.Add(device);
            UpdateStatus();
        });
        watcher.Updated += (_, update) => dialog.DispatcherQueue.TryEnqueue(() =>
        {
            if (!active) return;
            var device = devices.FirstOrDefault(d => d.Id == update.Id);
            if (device is null) return;
            device.Update(update);
            int index = devices.IndexOf(device);
            devices[index] = device;
        });
        watcher.Removed += (_, update) => dialog.DispatcherQueue.TryEnqueue(() =>
        {
            if (!active) return;
            var device = devices.FirstOrDefault(d => d.Id == update.Id);
            if (device is not null) devices.Remove(device);
            UpdateStatus();
        });
        watcher.EnumerationCompleted += (_, _) => dialog.DispatcherQueue.TryEnqueue(() =>
        {
            if (!active) return;
            completed = true;
            UpdateStatus();
        });
        dialog.Opened += (_, _) => { bar.BindVerticalViewport(scroll); watcher.Start(); };
        try
        {
            var result = await DialogService.ShowAsync(dialog);
            return result == ContentDialogResult.Primary && list.SelectedItem is DeviceInformation selected
                ? await CastingDevice.FromIdAsync(selected.Id) : null;
        }
        finally
        {
            active = false;
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) watcher.Stop();
        }
    }
}
