# -*- coding: utf-8 -*-
"""生成天气城市离线索引（Services/Weather/ChinaCities.Data.cs）。

数据源：阿里云 DataV.GeoAtlas areas_v3（省 + 地级市 + 县级，免费公开、无 key）。
- 省级：https://geo.datav.aliyun.com/areas_v3/bound/100000_full.json
- 市级：https://geo.datav.aliyun.com/areas_v3/bound/{省adcode}_full.json
- 县级：https://geo.datav.aliyun.com/areas_v3/bound/{市adcode}_full.json（不设区的地级市 404，跳过）
坐标：DataV 给 GCJ-02，Open-Meteo 用 WGS84，这里先转好再写进索引。
搜索索引：中文名 + 全拼 + 首字母（pypinyin），运行时纯本地匹配，零网络请求。

用法：python scripts/generate-weather-cities.py
"""
import json
import math
import re
import time
import urllib.request
from pathlib import Path

from pypinyin import Style, lazy_pinyin

OUT = Path(__file__).resolve().parents[1] / "Services" / "Weather" / "ChinaCities.Data.cs"
BASE = "https://geo.datav.aliyun.com/areas_v3/bound"

# GCJ-02 -> WGS84
X_PI = math.pi * 3000.0 / 180.0
A = 6378245.0
EE = 0.00669342162296594323


def out_of_china(lon, lat):
    return not (73.66 < lon < 135.05 and 3.86 < lat < 53.55)


def _dlat(x, y):
    ret = -100.0 + 2.0 * x + 3.0 * y + 0.2 * y * y + 0.1 * x * y + 0.2 * math.sqrt(abs(x))
    ret += (20.0 * math.sin(6.0 * x * math.pi) + 20.0 * math.sin(2.0 * x * math.pi)) * 2.0 / 3.0
    ret += (20.0 * math.sin(y * math.pi) + 40.0 * math.sin(y / 3.0 * math.pi)) * 2.0 / 3.0
    ret += (160.0 * math.sin(y / 12.0 * math.pi) + 320 * math.sin(y * math.pi / 30.0)) * 2.0 / 3.0
    return ret


def _dlon(x, y):
    ret = 300.0 + x + 2.0 * y + 0.1 * x * x + 0.1 * x * y + 0.1 * math.sqrt(abs(x))
    ret += (20.0 * math.sin(6.0 * x * math.pi) + 20.0 * math.sin(2.0 * x * math.pi)) * 2.0 / 3.0
    ret += (20.0 * math.sin(x * math.pi) + 40.0 * math.sin(x / 3.0 * math.pi)) * 2.0 / 3.0
    ret += (150.0 * math.sin(x / 12.0 * math.pi) + 300.0 * math.sin(x / 30.0 * math.pi)) * 2.0 / 3.0
    return ret


def gcj_to_wgs(lon, lat):
    if out_of_china(lon, lat):
        return lon, lat
    dlat = _dlat(lon - 105.0, lat - 35.0)
    dlon = _dlon(lon - 105.0, lat - 35.0)
    rad = lat / 180.0 * math.pi
    magic = 1 - EE * math.sin(rad) * math.sin(rad)
    sqrt_magic = math.sqrt(magic)
    dlat = dlat * 180.0 / ((A * (1 - EE)) / (magic * sqrt_magic) * math.pi)
    dlon = dlon * 180.0 / (A / sqrt_magic * math.cos(rad) * math.pi)
    return lon - dlon, lat - dlat


def fetch(url, retries=3):
    for attempt in range(retries):
        try:
            req = urllib.request.Request(url, headers={"User-Agent": "MiHomeHub/1.0 (city index build)"})
            with urllib.request.urlopen(req, timeout=30) as r:
                return json.load(r)
        except Exception:
            if attempt == retries - 1:
                raise
            time.sleep(0.6 * (attempt + 1))


def short_name(name):
    """行政全称 -> 日常简称（胶囊上放得下，也便于输入）。"""
    for suffix in ("特别行政区", "维吾尔自治区", "壮族自治区", "回族自治区", "自治区", "省", "市"):
        if name.endswith(suffix):
            return name[:-len(suffix)]
    return name


def make_entry(name, region, center, level, keep_suffix=False):
    if not center or len(center) < 2:
        return None
    lon, lat = float(center[0]), float(center[1])
    if out_of_china(lon, lat):
        return None
    wlon, wlat = gcj_to_wgs(lon, lat)
    short = name if keep_suffix else short_name(name)
    py = "".join(lazy_pinyin(short)).lower()
    abbr = "".join(lazy_pinyin(short, style=Style.FIRST_LETTER)).lower()
    py = re.sub(r"[^a-z]", "", py)
    abbr = re.sub(r"[^a-z]", "", abbr)
    return (short, name, py, abbr, region, level, round(wlat, 4), round(wlon, 4))


def q(s):
    return '"' + s.replace("\\", "\\\\").replace('"', '\\"') + '"'


def main():
    provinces = fetch(f"{BASE}/100000_full.json")["features"]
    entries = []
    seen_code = set()          # 按 adcode 去重（区/县同名极多，不能按名字去重）
    seen_key = set()           # 同一条（名字 + 归属）只留一次
    municipality = ("北京市", "天津市", "上海市", "重庆市")
    skipped_province = ("香港特别行政区", "澳门特别行政区", "台湾省")

    def add(name, region, center, level, keep_suffix):
        e = make_entry(name, region, center, level, keep_suffix)
        if not e:
            return
        if (e[0], e[4]) in seen_key:
            return
        seen_key.add((e[0], e[4]))
        entries.append(e)

    def fetch_children(code):
        try:
            return fetch(f"{BASE}/{code}_full.json").get("features", [])
        except Exception as ex:
            # 不设区的地级市（东莞 / 中山 / 儋州…）没有下一级文件，404 属正常
            if "404" not in str(ex):
                print(f"  ! {code} 下级拉取失败: {ex}")
            return []

    for f in provinces:
        p = f["properties"]
        name = p.get("name", "")
        code = p.get("adcode")
        center = p.get("center")
        if not name or not center or name in skipped_province:
            continue
        prov = short_name(name)
        add(name, "", center, 0, False)
        seen_code.add(code)

        # 直辖市下面挂的是区，直接当县级铺（北京 · 朝阳区），县一级才是用户真实要找的粒度
        if name in municipality:
            for cf in fetch_children(code):
                cp = cf["properties"]
                if cp.get("adcode") in seen_code:
                    continue
                add(cp.get("name", ""), prov, cp.get("center"), 2, True)
                seen_code.add(cp.get("adcode"))
            continue

        for cf in fetch_children(code):
            cp = cf["properties"]
            cname = cp.get("name", "")
            ccenter = cp.get("center")
            ccode = cp.get("adcode")
            if not cname or not ccenter or ccode in seen_code:
                continue
            seen_code.add(ccode)

            # 省直辖县级行政区划（仙桃 / 潜江 / 天门…）只是个壳，把它下面的县级市直接铺出来
            if cname == "省直辖县级行政区划":
                for df in fetch_children(ccode):
                    dp = df["properties"]
                    dcode = dp.get("adcode")
                    if dcode in seen_code:
                        continue
                    add(dp.get("name", ""), prov, dp.get("center"), 2, True)
                    seen_code.add(dcode)
                time.sleep(0.05)
                continue

            city = short_name(cname)
            add(cname, prov, ccenter, 1, False)

            # 再往下就是县 / 区 / 县级市：不设区的地级市在这一层没有文件，跳过
            for df in fetch_children(ccode):
                dp = df["properties"]
                dcode = dp.get("adcode")
                if dcode in seen_code:
                    continue
                add(dp.get("name", ""), f"{prov} · {city}", dp.get("center"), 2, True)
                seen_code.add(dcode)
            time.sleep(0.05)
        time.sleep(0.05)

    lines = [
        "// <auto-generated> 由 scripts/generate-weather-cities.py 生成，请勿手改。",
        "// 数据源：阿里云 DataV.GeoAtlas areas_v3（省 + 地级市 + 县级），坐标已由 GCJ-02 转 WGS84。",
        "// </auto-generated>",
        "",
        "namespace MiHomeHub.Services.Weather;",
        "",
        "/// <summary>全国省市县离线索引：中文名 / 全拼 / 首字母 三路匹配，运行时零网络。</summary>",
        "internal static class ChinaCities",
        "{",
        "    /// <summary>一条城市：显示名 / 全名 / 全拼 / 首字母 / 归属（省级为空、县级为「省 · 市」）/",
        "    /// 层级（0 = 省，1 = 地级市，2 = 县区）/ WGS84 纬度 / 经度。</summary>",
        "    internal sealed record Entry(",
        "        string Name, string FullName, string Pinyin, string Initials, string Region, int Level,",
        "        double Lat, double Lon);",
        "",
        "    internal static readonly Entry[] All =",
        "    [",
    ]
    for name, full, py, abbr, region, level, lat, lon in entries:
        lines.append(
            f"        new({q(name)}, {q(full)}, {q(py)}, {q(abbr)}, {q(region)}, {level}, "
            f"{lat:.4f}, {lon:.4f}),"
        )
    lines += ["    ];", "}", ""]
    OUT.write_text("\n".join(lines), encoding="utf-8-sig")
    print(f"生成 {OUT.name}: {len(entries)} 条 "
          f"(省 {sum(1 for e in entries if e[5] == 0)} / 市 {sum(1 for e in entries if e[5] == 1)}"
          f" / 县区 {sum(1 for e in entries if e[5] == 2)})")


if __name__ == "__main__":
    main()
