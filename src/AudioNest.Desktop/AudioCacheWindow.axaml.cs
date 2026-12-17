using AudioNest.Audio;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AudioNest.Desktop;

public partial class AudioCacheWindow : Window
{
    private const long GiB = 1L << 30;
    private readonly AudioCache _cache;
    private bool _working;

    public AudioCacheWindow(AudioCache cache)
    {
        InitializeComponent();
        _cache = cache;
        LimitBox.Text = (cache.LimitBytes / GiB).ToString();
        Opened += async (_, _) => await UpdateAsync(cache.Usage);
        Closing += (_, e) => e.Cancel = _working;
    }

    private async Task UpdateAsync(Func<AudioCacheUsage> operation, bool close = false)
    {
        if (_working) return;
        _working = true;
        ApplyCacheButton.IsEnabled = ClearCacheButton.IsEnabled = false;
        CacheStatus.Text = "";
        try
        {
            var usage = await Task.Run(operation);
            var size = usage.Bytes >= GiB ? $"{(double)usage.Bytes / GiB:N2} GiB" : $"{usage.Bytes / 1048576d:N1} MiB";
            UsageLabel.Text = $"{size} used · {usage.Entries} cached {(usage.Entries == 1 ? "file" : "files")}";
            ClearCacheButton.IsEnabled = usage.Entries != 0;
            if (usage.Bytes > usage.LimitBytes) CacheStatus.Text = "Some files are in use. Try clearing the cache later.";
            else if (close && IsVisible)
            {
                _working = false;
                Close();
            }
        }
        catch (Exception error) { CacheStatus.Text = error.Message; }
        finally
        {
            ApplyCacheButton.IsEnabled = true;
            _working = false;
        }
    }

    private async void ClearClick(object? sender, RoutedEventArgs e)
    {
        await UpdateAsync(_cache.Clear);
        if (CacheStatus.Text == "")
            CacheStatus.Text = ClearCacheButton.IsEnabled ? "Some files could not be cleared." :
                "Cache cleared. Files still in use release their space when closed.";
    }

    private async void ApplyClick(object? sender, RoutedEventArgs e)
    {
        if (!int.TryParse(LimitBox.Text, out var limit) || limit is < 0 or > 65536)
        {
            CacheStatus.Text = "Enter a whole number from 0 to 65536 GiB.";
            return;
        }
        await UpdateAsync(() => _cache.SetLimit(limit * GiB), close: true);
    }

    private void CancelClick(object? sender, RoutedEventArgs e) => Close();
}
