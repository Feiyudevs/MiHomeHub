// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Services;
using MiHomeHub.Services.Weather;

namespace MiHomeHub.ViewModels;

/// <summary>城市候选：显示名 + 归属（省 · 国家，常用城市为空）+ 坐标 + 是否当前城市。</summary>
public sealed record CityPickItem(
    string Name, string Region, double Lat, double Lon, bool IsCurrent = false);

/// <summary>
/// 首页问候区右上角的天气胶囊（点一下可换城市）。
///
/// 数据侧完全复用桌面天气组件那套（<see cref="WeatherData"/>，Open-Meteo 免 key）：
/// 默认北京，每个家庭各记一个换过的城市（<see cref="WeatherCityStore"/>），
/// 切换家庭时天气跟着切过去，每 20 分钟自动刷一次。
/// 城市选择走「先铺常用城市、点选即换；想找别的就搜一次，搜到候选点一个才换」——
/// 从不因为输入框里敲了半个城市名就悄悄把首页读数换掉。
/// </summary>
public partial class MainViewModel
{
    /// <summary>自动刷新间隔：天气没什么可抢的实时性，20 分钟一次足够。</summary>
    private static readonly TimeSpan WeatherRefreshInterval = TimeSpan.FromMinutes(20);

    private WeatherCityStore.City _weatherPlace =
        new(WeatherCityStore.DefaultCity, WeatherCityStore.DefaultLat, WeatherCityStore.DefaultLon);

    /// <summary>当前城市是哪个家庭选的：家庭一换就读那一家自己记的城市。</summary>
    private string _weatherHomeId = "";

    private DispatcherTimer? _weatherTimer;

    /// <summary>本次运行是否已经记过一条「首拉结果」，避免每次刷新都往 crash.log 里写。</summary>
    private bool _weatherFirstLogged;

    /// <summary>搜索序号：连着搜两次时，只有最后一次的结果允许落进列表。</summary>
    private int _weatherSearchSeq;

    /// <summary>当前城市的显示名（胶囊上那一段）。</summary>
    [ObservableProperty] private string _weatherCity = WeatherCityStore.DefaultCity;

    /// <summary>大号温度，例如「26°」；没拿到数据时是「--°」。</summary>
    [ObservableProperty] private string _weatherTempText = "--°";

    /// <summary>天气描述（晴 / 多云 / 小雨…）。</summary>
    [ObservableProperty] private string _weatherDescText = "天气加载中";

    /// <summary>当天最高最低，放在描述后面一档淡色里。</summary>
    [ObservableProperty] private string _weatherRangeText = "";

    /// <summary>WMO 天气代码，只用来挑图标（见 WeatherIconConverter）。</summary>
    [ObservableProperty] private int _weatherCode = 2;

    /// <summary>是否已经拿到过一份有效读数：没有时胶囊只用占位文案，不显示假数字。</summary>
    [ObservableProperty] private bool _weatherHasData;

    /// <summary>完整预报（7 天 + 逐时 + 当天细节）：首页天气卡与桌面天气卡共用这份数据源。</summary>
    [ObservableProperty] private WeatherData.Forecast? _weatherForecast;

    [ObservableProperty] private bool _weatherLoading;

    /// <summary>浮层是否展开（鼠标移入胶囊即展开，移出两侧再收）。</summary>
    [ObservableProperty] private bool _weatherPickerOpen;

    /// <summary>城市搜索框里的文字。</summary>
    [ObservableProperty] private string _weatherSearchText = "";

    [ObservableProperty] private bool _weatherSearchBusy;

    /// <summary>搜过了但没有结果：浮层里给一句明确的「没找到」，不留一块空白。</summary>
    [ObservableProperty] private bool _weatherNoResult;

    /// <summary>浮层列表上方的小标题（常用城市 / 搜索结果 / 没有找到…）。</summary>
    [ObservableProperty] private string _weatherListTitle = "常用城市";

    /// <summary>当前铺的是常用城市（标签流）还是搜索结果（列表）：决定弹窗里用哪套排版。</summary>
    [ObservableProperty] private bool _weatherShowingPopular = true;

    /// <summary>浮层顶部的当天细节：体感 / 湿度 / 风向风力；没数据时为空。</summary>
    [ObservableProperty] private string _weatherDetailText = "";

    /// <summary>浮层右上角的更新时间。</summary>
    [ObservableProperty] private string _weatherUpdatedText = "";

    /// <summary>天气卡顶行的更新时间（「HH:mm 更新」，与 Zonex 天气组件一致）。</summary>
    [ObservableProperty] private string _weatherCardUpdatedText = "";

    /// <summary>城市候选列表（常用城市 或 搜索结果，二选一）。</summary>
    public ObservableCollection<CityPickItem> WeatherCities { get; } = new();

    /// <summary>启动时挂上：读上次家庭的城市、铺常用城市、立刻拉一次，然后按时刷新。</summary>
    private void InitWeather()
    {
        WeatherData.Log = Log;
        WeatherSettings.Changed += OnWeatherSettingsChanged;
        // 启动时家庭列表还没回来，先用上次选中的家庭回填；等 SelectedHome 落定再校正一次
        _weatherHomeId = SelectedHome?.Id ?? AppSettingsStore.HomeId;
        _weatherPlace = WeatherCityStore.Load(_weatherHomeId);
        WeatherCity = _weatherPlace.Name;
        // 第一次在这个家庭下用天气：把它当时显示的城市钉成这家自己的，之后别家换城市不会牵动它
        if (_weatherHomeId.Length > 0 && !WeatherCityStore.Has(_weatherHomeId))
            WeatherCityStore.Save(_weatherHomeId, _weatherPlace);
        ShowPopularCities();

        _weatherTimer = new DispatcherTimer { Interval = WeatherRefreshInterval };
        _weatherTimer.Tick += (_, _) => _ = RefreshWeatherAsync();
        _weatherTimer.Start();

        _ = RefreshWeatherAsync();
    }

    /// <summary>
    /// 切换家庭时把天气也切到这个家庭：每家各记一份城市，没记过就沿用上一次那份。
    /// 城市真的变了才清读数重拉，避免同名城市来回切也闪一下。
    /// </summary>
    private void ApplyWeatherHome(string? homeId)
    {
        var key = (homeId ?? "").Trim();
        if (string.Equals(key, _weatherHomeId, StringComparison.Ordinal)) return;
        _weatherHomeId = key;
        if (_weatherTimer is null) return;   // 天气模块还没挂上，启动流程会按 _weatherHomeId 读

        var city = WeatherCityStore.Load(key);
        // 这个家庭第一次被切到：把兜底城市钉成它自己的，之后别家换城市不会牵动它
        if (key.Length > 0 && !WeatherCityStore.Has(key)) WeatherCityStore.Save(key, city);
        var samePlace = Math.Abs(city.Lat - _weatherPlace.Lat) < 0.0001
                        && Math.Abs(city.Lon - _weatherPlace.Lon) < 0.0001;
        _weatherPlace = city;
        WeatherCity = city.Name;
        if (samePlace) return;

        // 旧读数属于上一个家庭的城市，先清掉，免得「北京的 26°」挂在新家庭名下
        WeatherHasData = false;
        WeatherForecast = null;
        WeatherTempText = "--°";
        WeatherDescText = "正在获取…";
        WeatherRangeText = "";
        WeatherDetailText = "";
        WeatherData.ClearCache();

        Log($"[天气] 跟随家庭切换：{city.Name}（{WeatherCityStore.CoordText(city)}）");
        _ = RefreshWeatherAsync();
    }

    /// <summary>换城市弹窗列表下方那行搜索说明。</summary>
    public string WeatherSourceHint => "全国省市县离线可搜；点一个候选才切换";

    private int _weatherConfigSeq;

    /// <summary>
    /// 设置里改了和风 key / host：落盘已由设置完成，这里清缓存、稍等一下再重拉，
    /// 避免边输入边每敲一个字就打一次接口。
    /// </summary>
    private async void OnWeatherSettingsChanged()
    {
        OnPropertyChanged(nameof(WeatherSourceHint));
        WeatherData.ClearCache();
        var seq = ++_weatherConfigSeq;
        await Task.Delay(900);
        if (seq != _weatherConfigSeq) return;
        await RefreshWeatherAsync();
    }

    /// <summary>拉一次当前城市的天气；失败时保留上一份读数（首拉失败则明确写「暂不可用」）。</summary>
    private async Task RefreshWeatherAsync()
    {
        WeatherLoading = true;
        var ok = false;
        try
        {
            var forecast = await WeatherData.GetForecastAsync(_weatherPlace.Lat, _weatherPlace.Lon);
            if (forecast is null)
            {
                if (!WeatherHasData)
                {
                    WeatherDescText = "天气暂不可用";
                    WeatherRangeText = "";
                }
                return;
            }
            ApplyForecast(forecast);
            ok = true;
        }
        catch (Exception ex)
        {
            Log($"[天气] 更新失败：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            WeatherLoading = false;
            // 只在本次运行第一次拉取时留一条现场记录：用户报「天气不显示」时一眼看出是网络还是解析
            if (!_weatherFirstLogged)
            {
                _weatherFirstLogged = true;
                RuntimeDiagnostics.Note($"weather 首拉 ok={ok} city={WeatherCity}");
            }
        }
    }

    /// <summary>把一次拉取摊成胶囊上的几段文字（顺带算体感/湿度/风这几项浮层细节）。</summary>
    private void ApplyForecast(WeatherData.Forecast forecast)
    {
        WeatherHasData = true;
        WeatherForecast = forecast;
        WeatherCode = forecast.CurrentCode;
        WeatherTempText = $"{Math.Round(forecast.CurrentTemp)}°";
        WeatherDescText = WeatherData.Describe(forecast.CurrentCode);

        var today = forecast.Days.Count > 0 ? forecast.Days[0] : null;
        WeatherRangeText = today is null
            ? ""
            : $"最高 {Math.Round(today.Tmax)}° / 最低 {Math.Round(today.Tmin)}°";

        var detail = forecast.Today;
        var parts = new System.Collections.Generic.List<string>(3);
        if (detail is not null)
        {
            if (!double.IsNaN(detail.FeelsLike)) parts.Add($"体感 {Math.Round(detail.FeelsLike)}°");
            if (!double.IsNaN(detail.Humidity)) parts.Add($"湿度 {Math.Round(detail.Humidity)}%");
            if (!double.IsNaN(detail.WindKmh))
            {
                var dir = WeatherData.WindDirText(detail.WindDeg);
                parts.Add($"{(dir.Length > 0 ? dir + "风 " : "风 ")}{BeaufortText(detail.WindKmh)}");
            }
        }
        WeatherDetailText = string.Join(" · ", parts);
        WeatherUpdatedText = $"更新于 {forecast.FetchedAt:HH:mm}";
        WeatherCardUpdatedText = $"{forecast.FetchedAt:HH:mm} 更新";
    }

    /// <summary>km/h → 蒲福风级的中文写法（「2 级」），接口给的是 km/h 而不是级。</summary>
    private static string BeaufortText(double kmh)
    {
        if (double.IsNaN(kmh) || kmh < 0) return "--";
        double[] upper = [1, 5, 11, 19, 28, 38, 49, 61, 74, 88, 102, 117];
        var level = upper.Length;
        for (var i = 0; i < upper.Length; i++)
        {
            if (kmh <= upper[i]) { level = i; break; }
        }
        return $"{level.ToString(CultureInfo.InvariantCulture)} 级";
    }

    /// <summary>点天气胶囊：弹出城市选择弹窗；列表里放的是常用城市（除非搜索框里还有字）。</summary>
    [RelayCommand]
    private void OpenWeatherPicker()
    {
        if (!WeatherPickerOpen && string.IsNullOrWhiteSpace(WeatherSearchText)) ShowPopularCities();
        WeatherPickerOpen = true;
    }

    /// <summary>换城市弹窗关掉时顺手把「天气源设置」面板收起来，下次打开不还摊着。</summary>
    partial void OnWeatherPickerOpenChanged(bool value)
    {
        if (!value) WeatherSettings.Close();
    }

    /// <summary>关闭弹窗：遮罩点击 / Esc / 右上角 × 都走这里。</summary>
    [RelayCommand]
    private void CloseWeatherPicker() => WeatherPickerOpen = false;

    /// <summary>
    /// 桌面天气卡弹出的独立城市窗打开前铺一次列表（常用城市）。
    /// 和 <see cref="OpenWeatherPicker"/> 的区别：只准备数据，不置开 <see cref="WeatherPickerOpen"/>——
    /// 那是主界面内嵌弹窗的开关，独立窗自己有一扇窗，不该顺手把主界面的弹窗也打开。
    /// </summary>
    public void PrepareWeatherPicker()
    {
        if (string.IsNullOrWhiteSpace(WeatherSearchText)) ShowPopularCities();
    }

    /// <summary>独立城市窗关掉后复位：清掉搜索词、列表退回常用城市，下次打开不继承上次的半截搜索。</summary>
    public void ResetWeatherPicker()
    {
        WeatherSettings.Close();
        WeatherSearchText = "";
        ShowPopularCities();
    }

    /// <summary>铺常用城市（默认就是北京排第一，当前城市带「当前」小标）。</summary>
    private void ShowPopularCities()
    {
        WeatherCities.Clear();
        foreach (var city in WeatherCityStore.Popular)
        {
            WeatherCities.Add(new CityPickItem(city.Name, "", city.Lat, city.Lon,
                IsCurrent(city.Lat, city.Lon)));
        }
        WeatherListTitle = "常用城市";
        WeatherShowingPopular = true;
        WeatherNoResult = false;
    }

    /// <summary>当前浮层里这一项是不是正在用的城市（0.01° ≈ 1km，够用）。</summary>
    private bool IsCurrent(double lat, double lon)
        => Math.Abs(_weatherPlace.Lat - lat) < 0.01 && Math.Abs(_weatherPlace.Lon - lon) < 0.01;

    /// <summary>搜索城市：输入为空就退回常用城市；有结果只铺候选，点选才真的换。</summary>
    [RelayCommand]
    private async Task SearchWeatherCityAsync()
    {
        var query = (WeatherSearchText ?? "").Trim();
        var seq = ++_weatherSearchSeq;
        if (query.Length == 0)
        {
            WeatherSearchBusy = false;
            ShowPopularCities();
            return;
        }

        WeatherSearchBusy = true;
        try
        {
            var places = await WeatherData.SearchCitiesAsync(query);
            if (seq != _weatherSearchSeq) return;   // 期间又搜了一次，这次结果作废

            WeatherShowingPopular = false;   // 搜索结果走列表排版（带省份归属），不再用标签流
            WeatherCities.Clear();
            foreach (var place in places)
            {
                WeatherCities.Add(new CityPickItem(place.Name, place.Region,
                    place.Lat, place.Lon, IsCurrent(place.Lat, place.Lon)));
            }
            WeatherNoResult = places.Count == 0;
            WeatherListTitle = places.Count > 0 ? $"搜索结果 · {places.Count} 个" : $"没有找到「{query}」";
        }
        catch (Exception ex)
        {
            Log($"[天气] 搜索失败：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            if (seq == _weatherSearchSeq) WeatherSearchBusy = false;
        }
    }

    /// <summary>点选一个城市：记下来、立刻重拉，并把浮层收起、搜索框清空。</summary>
    [RelayCommand]
    private void PickWeatherCity(CityPickItem? item)
    {
        if (item is null) return;
        if (IsCurrent(item.Lat, item.Lon))
        {
            // 点的是当前城市：不用重拉，收起浮层即可
            WeatherPickerOpen = false;
            WeatherSearchText = "";
            ShowPopularCities();
            return;
        }

        _weatherPlace = new WeatherCityStore.City(item.Name, item.Lat, item.Lon);
        WeatherCity = item.Name;
        WeatherCityStore.Save(_weatherHomeId, _weatherPlace);

        // 旧读数属于上一个城市，先清掉，免得「北京的 26°」挂在广州名下
        WeatherHasData = false;
        WeatherForecast = null;
        WeatherTempText = "--°";
        WeatherDescText = "正在获取…";
        WeatherRangeText = "";
        WeatherDetailText = "";
        WeatherPickerOpen = false;
        WeatherSearchText = "";
        ShowPopularCities();
        WeatherData.ClearCache();

        Log($"[天气] 切换城市：{item.Name}（{WeatherCityStore.CoordText(_weatherPlace)}）");
        _ = RefreshWeatherAsync();
    }

    /// <summary>手动刷新（浮层右上角的刷新键）：清缓存后重拉当前城市。</summary>
    [RelayCommand]
    private async Task RefreshWeatherNowAsync()
    {
        WeatherData.ClearCache();
        await RefreshWeatherAsync();
    }
}
