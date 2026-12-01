using GuideMate.Vision;
using System.Threading;

namespace GuideMate.App;

public sealed partial class MainWindow
{
    private sealed record MapChoice(string? Id, string Name);

    private readonly TextBlock _mapResourceStatus = Ui.Text("", 12, Ui.Muted);
    private readonly ComboBox _mapChoice = new() { Height = 36, DisplayMemberPath = nameof(MapChoice.Name), Margin = new(0, 4, 0, 6) };
    private StackPanel? _mapResourcePanel;
    private Button? _mapResourceButton;
    private CancellationTokenSource? _mapResourceOperation;
    private BuiltInMapAssets.MapUpdate? _availableMapUpdate;
    private bool _mapResourceDownloading;
    private bool _hasMultiMapResources, _syncingMapChoice;
    private int _mapChoicesRevision;

    private StackPanel BuildMapResourcePanel()
    {
        _mapResourcePanel = new StackPanel();
        System.Windows.Automation.AutomationProperties.SetName(_mapChoice, "内置地图与楼层");
        _mapChoice.SelectionChanged += (_, _) =>
        {
            if (_syncingMapChoice || _mapChoice.SelectedItem is not MapChoice choice || choice.Id == MapProfile.BuiltInMapId) return;
            if (!CanConfigureMap()) { _mapChoice.SelectedValue = MapProfile.BuiltInMapId; return; }
            _settings.MapTracking = MapProfile with { BuiltInMapId = choice.Id };
            SaveSettings();
            _mapStatus.Text = "内置地图：" + choice.Name;
        };
        _mapChoice.SelectedValuePath = nameof(MapChoice.Id);
        _mapResourcePanel.Children.Add(_mapChoice);
        SetMapChoices(null);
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

    private async Task LoadMapChoicesAsync()
    {
        if (!string.IsNullOrEmpty(MapProfile.AtlasPath)) return;
        var revision = ++_mapChoicesRevision;
        var cache = await BuiltInMapAssets.FindCachedAsync(_dataPath, CancellationToken.None);
        if (!_closing && revision == _mapChoicesRevision) SetMapChoices(cache);
    }

    private void SetMapChoices(BuiltInMapAssets.CachedMap? cache)
    {
        _mapChoicesRevision++;
        _hasMultiMapResources = cache?.HasMultipleMaps == true;
        var maps = cache?.Maps ?? [BuiltInMapAssets.SurfaceMap];
        var choices = new List<MapChoice> { new(null, _hasMultiMapResources ? "自动切换地图与楼层" : "自动切换（当前仅地表）") };
        choices.AddRange(maps.Select(map => new MapChoice(map.Id, map.Name)));
        var selected = choices.Find(choice => choice.Id == MapProfile.BuiltInMapId);
        if (selected == null)
        {
            selected = new(MapProfile.BuiltInMapId, "上次选择的地图（资源未安装）");
            choices.Add(selected);
        }
        _syncingMapChoice = true;
        _mapChoice.ItemsSource = choices;
        _mapChoice.SelectedItem = selected;
        _syncingMapChoice = false;
        RefreshMapResourcePanel();
    }

    private string MapDisplayName(string? id) => id == null ? _mapSingleName ?? "重新定位中"
        : (_mapChoice.ItemsSource as IEnumerable<MapChoice>)?.FirstOrDefault(choice => choice.Id == id)?.Name ?? id;

    private void RefreshMapResourcePanel()
    {
        if (_mapResourcePanel == null || _mapResourceButton == null) return;
        _mapResourcePanel.Visibility = string.IsNullOrEmpty(_settings.MapTracking?.AtlasPath)
            ? Visibility.Visible : Visibility.Collapsed;
        _mapSettings.Header = _mapResourcePanel.Visibility == Visibility.Visible && _availableMapUpdate != null
            ? _hasMultiMapResources ? "地图设置 · 有地图更新" : "地图设置 · 可安装多地图" : "地图设置";
        _mapResourceStatus.Visibility = string.IsNullOrEmpty(_mapResourceStatus.Text)
            ? Visibility.Collapsed : Visibility.Visible;
        var label = _mapResourceDownloading ? "取消下载" : _availableMapUpdate is { } update
            ? _hasMultiMapResources ? $"下载地图 {update.Version}" : $"安装多地图资源 {update.Version}" : "检查地图更新";
        SetMapButtonLabel(_mapResourceButton, "\uE895", label);
        _mapResourceButton.IsEnabled = _mapResourceOperation == null
            || (_mapResourceDownloading && !_mapResourceOperation.IsCancellationRequested);
    }

    private async Task RunMapResourceUpdateAsync(BuiltInMapAssets.CachedMap? cache = null, BuiltInMapAssets.MapUpdate? update = null)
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
                cache ??= await BuiltInMapAssets.FindCachedAsync(_dataPath, operation.Token);
                SetMapChoices(cache);
                _availableMapUpdate = await BuiltInMapAssets.CheckForUpdateAsync(cache?.Version, operation.Token,
                    installMultiMap: !_hasMultiMapResources);
                var action = _hasMultiMapResources ? "发现新版" : "可安装多地图资源";
                _mapResourceStatus.Text = _availableMapUpdate is { } available
                    ? $"{action} {available.Version} · {available.PackageSize / 1048576d:0} MiB"
                    : $"地图资源 {(cache?.Version.ToString() ?? BuiltInMapAssets.Version)} 已是最新版本。";
            }
            else
            {
                var progress = new Progress<string>(message =>
                {
                    if (!_closing && _mapResourceOperation == operation && !operation.IsCancellationRequested)
                        _mapResourceStatus.Text = message;
                });
                await BuiltInMapAssets.DownloadMultiMapUpdateAsync(_dataPath, update, MapAtlasSet.BuildAssets, progress, operation.Token);
                _availableMapUpdate = null;
                SetMapChoices(await BuiltInMapAssets.FindCachedAsync(_dataPath, CancellationToken.None));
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
