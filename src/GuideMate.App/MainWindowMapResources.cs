using GuideMate.Vision;
using System.Threading;

namespace GuideMate.App;

public sealed partial class MainWindow
{
    private readonly TextBlock _mapResourceStatus = Ui.Text("", 12, Ui.Muted);
    private StackPanel? _mapResourcePanel;
    private Button? _mapResourceButton;
    private CancellationTokenSource? _mapResourceOperation;
    private BuiltInMapAssets.MapUpdate? _availableMapUpdate;
    private bool _mapResourceDownloading;

    private StackPanel BuildMapResourcePanel()
    {
        _mapResourcePanel = new StackPanel();
        _mapResourceButton = Ui.Command("\uE895", "检查地图更新", async () =>
        {
            if (_mapResourceDownloading)
            {
                _mapResourceOperation?.Cancel();
                RefreshMapResourcePanel();
            }
            else await RunMapResourceUpdateAsync(update: _availableMapUpdate);
        });
        _mapResourcePanel.Children.Add(_mapResourceButton);
        _mapResourceStatus.TextWrapping = TextWrapping.Wrap;
        _mapResourceStatus.Margin = new(2, 4, 2, 6);
        _mapResourcePanel.Children.Add(_mapResourceStatus);
        RefreshMapResourcePanel();
        return _mapResourcePanel;
    }

    private void RefreshMapResourcePanel()
    {
        if (_mapResourcePanel == null || _mapResourceButton == null) return;
        _mapResourcePanel.Visibility = string.IsNullOrEmpty(_settings.MapTracking?.AtlasPath)
            ? Visibility.Visible : Visibility.Collapsed;
        _mapSettings.Header = _mapResourcePanel.Visibility == Visibility.Visible && _availableMapUpdate != null
            ? "地图设置 · 有地图更新" : "地图设置";
        _mapResourceStatus.Visibility = string.IsNullOrEmpty(_mapResourceStatus.Text)
            ? Visibility.Collapsed : Visibility.Visible;
        var label = _mapResourceDownloading ? "取消下载" : _availableMapUpdate is { } update
            ? $"下载地图 {update.Version}" : "检查地图更新";
        SetMapButtonLabel(_mapResourceButton, "\uE895", label);
        _mapResourceButton.IsEnabled = _mapResourceOperation == null
            || (_mapResourceDownloading && !_mapResourceOperation.IsCancellationRequested);
    }

    private async Task RunMapResourceUpdateAsync(Version? currentVersion = null, BuiltInMapAssets.MapUpdate? update = null)
    {
        if (_closing || _mapResourceOperation != null || !string.IsNullOrEmpty(_settings.MapTracking?.AtlasPath)) return;
        using var operation = new CancellationTokenSource();
        _mapResourceOperation = operation;
        _mapResourceDownloading = update != null;
        _mapResourceStatus.Text = update == null ? "正在检查 BetterGI 地图更新…" : $"正在下载地图 {update.Version}…";
        RefreshMapResourcePanel();
        try
        {
            if (update == null)
            {
                currentVersion ??= (await BuiltInMapAssets.FindCachedAsync(_dataPath, operation.Token))?.Version;
                _availableMapUpdate = await BuiltInMapAssets.CheckForUpdateAsync(currentVersion, operation.Token);
                _mapResourceStatus.Text = _availableMapUpdate is { } available
                    ? $"发现新版 {available.Version} · {available.PackageSize / 1048576d:0} MiB"
                    : $"地图资源 {(currentVersion?.ToString() ?? BuiltInMapAssets.Version)} 已是最新版本。";
            }
            else
            {
                var progress = new Progress<string>(message =>
                {
                    if (!_closing && _mapResourceOperation == operation && !operation.IsCancellationRequested)
                        _mapResourceStatus.Text = message;
                });
                await BuiltInMapAssets.DownloadUpdateAsync(_dataPath, update, directory =>
                {
                    using var locator = new MapLocator(directory);
                }, progress, operation.Token);
                _availableMapUpdate = null;
                _mapResourceStatus.Text = $"地图 {update.Version} 已安装，下次启动地图跟随时使用。";
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            _mapResourceStatus.Text = "地图更新已取消。";
        }
        catch (Exception ex)
        {
            _mapResourceStatus.Text = update == null
                ? "无法检查地图更新，仍可使用已缓存地图。"
                : $"地图更新失败，仍可使用已缓存地图。{ex.Message}";
        }
        finally
        {
            _mapResourceOperation = null;
            _mapResourceDownloading = false;
            if (!_closing) RefreshMapResourcePanel();
        }
    }
}
