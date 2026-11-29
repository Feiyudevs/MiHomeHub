// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>
/// 曲目信息只读探针：用米家登录态换小爱服务令牌，逐台打印 player_get_play_status 的基础字段。
///
/// 用法：MiHomeHub.exe --media-probe [did]
/// 输出：%APPDATA%\Feiyu\MiHomeHub\speaker-probe\media.txt
/// </summary>
internal static class MediaProbe
{
    public static async Task RunAsync(string? did, long? seekMs = null, string? seekMedia = null, bool playFirst = false, bool playlist = false, int? playIndex = null, string? act = null)
    {
        var dir = Path.Combine(AppPaths.Dir, "speaker-probe");
        Directory.CreateDirectory(dir);
        var outPath = Path.Combine(dir, "media.txt");
        var sb = new StringBuilder();
        void W(string s)
        {
            Console.WriteLine(s);
            sb.AppendLine(s);
        }
        void Flush() => File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));

        W($"曲目信息探针  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        var auth = MijiaAuth.LoadOrEmpty();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken))
        {
            W("!! 没有登录态");
            Flush();
            return;
        }
        if (!auth.HasValidAuth() && !await auth.RefreshServiceTokenAsync())
        {
            W($"!! 续期失败：{auth.LastRefreshError ?? "未知"}");
            Flush();
            return;
        }

        var client = new MijiaClient(auth);
        var devices = await client.GetAllDevicesAsync();
        var speakers = devices.Where(d => d.IsSpeaker ||
                                          (d.SpecType ?? "").Contains("speaker", StringComparison.OrdinalIgnoreCase)).ToList();
        if (!string.IsNullOrWhiteSpace(did))
            speakers = speakers.Where(d => d.Did == did).ToList();

        W($"设备总数 {devices.Count}，候选音箱 {speakers.Count}");
        if (speakers.Count == 0)
        {
            W($"!! 没有匹配的音箱（did={did}）");
            Flush();
            return;
        }

        using var mina = new MinaClient(auth);
        foreach (var d in speakers)
        {
            var spec = await DeviceSpecService.GetAsync(client, d);
            if (spec != null) d.ApplySpec(spec);
            W("");
            W($"== {d.Name}  did={d.Did}  model={d.Model}  在线={d.IsOnline}");
            W($"  miot play={d.PlaySiid}/{d.PlayAiid} pause={d.PauseSiid}/{d.PauseAiid} toggle={d.TogglePlaySiid}/{d.TogglePlayAiid} prev={d.PreviousSiid}/{d.PreviousAiid} next={d.NextSiid}/{d.NextAiid}");
            W($"  miot volume={d.SpeakerVolumeSiid}/{d.SpeakerVolumePiid} text={d.TextDirectiveSiid}/{d.TextDirectiveAiid} playingState={d.PlayingStateSiid}/{d.PlayingStatePiid} speaker={d.IsSpeaker}");
            var status = await mina.GetPlayStatusAsync(d.Did);
            if (status is null && playFirst)
            {
                W($"  !! 读取失败，先试 MIoT 播放动作：{mina.LastError ?? "未知原因"}");
                if (d.PlaySiid > 0)
                    await client.RunActionAsync(d.TargetDid, d.PlaySiid, d.PlayAiid);
                else if (d.TogglePlaySiid > 0)
                    await client.RunActionAsync(d.TargetDid, d.TogglePlaySiid, d.TogglePlayAiid);
                else
                {
                    W("  !! MIoT 没有播放动作，改走 player_play_operation");
                    var pok = await mina.PlayOperationAsync(d.Did, "play");
                    W($"  play={pok}  {mina.LastError}");
                }
                await Task.Delay(1800);
                status = await mina.GetPlayStatusAsync(d.Did);
            }
            if (status is null)
            {
                W($"  !! 读取失败：{mina.LastError ?? "未知原因"}");
                continue;
            }

            W($"  status={status.Status}  volume={status.Volume}");
            if (act != null)
            {
                if (act == "play-music")
                {
                    W("  act=play-music  player_play_music {}");
                    var raw = await mina.GetUbusInfoRawAsync(d.Did, "player_play_music", "{}");
                    W($"  empty={raw}  {mina.LastError}");
                    await Task.Delay(5000);
                    var after1 = await mina.GetPlayStatusAsync(d.Did);
                    W($"  after empty status={after1?.Status} title={after1?.Title}  {mina.LastError}");

                    W("  act=play-music  player_play_music {media:app_android}");
                    var raw2 = await mina.GetUbusInfoRawAsync(d.Did, "player_play_music", "{\"media\":\"app_android\"}");
                    W($"  media={raw2}  {mina.LastError}");
                    await Task.Delay(5000);
                    var after2 = await mina.GetPlayStatusAsync(d.Did);
                    W($"  after media status={after2?.Status} title={after2?.Title}  {mina.LastError}");

                    W("  act=play-music  player_play_operation action=play_music");
                    var op = await mina.PlayOperationAsync(d.Did, "play_music");
                    W($"  op play_music={op}  {mina.LastError}");
                    await Task.Delay(5000);
                    var after3 = await mina.GetPlayStatusAsync(d.Did);
                    W($"  after op status={after3?.Status} title={after3?.Title}  {mina.LastError}");
                    continue;
                }
                if (act == "stop-mina")
                {
                    W("  act=stop-mina  player_play_operation action=stop");
                    var ok = await mina.PlayOperationAsync(d.Did, "stop");
                    W($"  player_play_operation stop={ok}  {mina.LastError}");
                    await Task.Delay(5000);
                    var afterStop = await mina.GetPlayStatusAsync(d.Did);
                    W($"  after stop status={afterStop?.Status} title={afterStop?.Title}  {mina.LastError}");
                    continue;
                }
                if (act == "music-url")
                {
                    var url = "http://ngcdn003.cnr.cn/live/yyzs/index.m3u8";
                    W($"  act=music-url  {url}");
                    var mok = await mina.PlayMusicUrlAsync(d.Did, url);
                    W($"  player_play_music={mok}  {mina.LastError}");
                    await Task.Delay(8000);
                    var afterMusic = await mina.GetPlayStatusAsync(d.Did);
                    W($"  after music-url status={afterMusic?.Status} title={afterMusic?.Title}  {mina.LastError}");
                    continue;
                }
                if (act == "url")
                {
                    var url = "http://ngcdn003.cnr.cn/live/yyzs/index.m3u8";
                    W($"  act=url  {url}");
                    await mina.SetVolumeAsync(d.Did, 20);
                    var uok = await mina.PlayUrlAsync(d.Did, url);
                    W($"  player_play_url={uok}  {mina.LastError}");
                    await Task.Delay(8000);
                    var afterUrl = await mina.GetPlayStatusAsync(d.Did);
                    W($"  after url status={afterUrl?.Status} position={afterUrl?.PositionMs}ms title={afterUrl?.Title}  {mina.LastError}");
                    await mina.SetVolumeAsync(d.Did, status.Volume);
                    W($"  restored volume={status.Volume}");
                    continue;
                }
                if (act == "latest")
                {
                    var raw = await mina.GetUbusInfoRawAsync(d.Did, "player_get_latest_playlist");
                    W($"  latest={raw?[..Math.Min(raw?.Length ?? 0, 3000)]}");
                    continue;
                }
                if (act == "songinfo-raw")
                {
                    W($"  act=songinfo-raw audio_id={status.AudioId}");
                    await mina.GetSongInfosAsync(d.Did, new[] { status.AudioId });
                    W($"  raw={mina.LastRawSongInfo?[..Math.Min(mina.LastRawSongInfo?.Length ?? 0, 1500)]}");
                    continue;
                }
                if (act == "mina-radio")
                {
                    W("  act=mina-radio  player_play_operation action=play_radio");
                    var ok = await mina.PlayOperationAsync(d.Did, "play_radio");
                    W($"  player_play_operation play_radio={ok}  {mina.LastError}");
                    var okPlay = await mina.PlayOperationAsync(d.Did, "play");
                    W($"  player_play_operation play={okPlay}  {mina.LastError}");
                    await Task.Delay(6000);
                    var afterMinaRadio = await mina.GetPlayStatusAsync(d.Did);
                    W($"  after mina radio status={afterMinaRadio?.Status} position={afterMinaRadio?.PositionMs}ms title={afterMinaRadio?.Title}  {mina.LastError}");
                    foreach (var media in new[] { "app_android", "app_ios", "common" })
                    {
                        var raw = await mina.GetUbusInfoRawAsync(d.Did, "player_get_play_status",
                            System.Text.Json.JsonSerializer.Serialize(new { media }));
                        if (!string.IsNullOrEmpty(raw))
                            W($"  raw[{media}]={raw[..Math.Min(raw.Length, 500)]}");
                    }
                    continue;
                }
                if (act == "tts")
                {
                    W("  act=tts  mibrain text_to_speech text=播放音乐");
                    var raw = await mina.GetUbusInfoRawAsync(d.Did, "text_to_speech", "{\"text\":\"播放音乐\"}", "mibrain");
                    W($"  raw={raw}  {mina.LastError}");
                    await Task.Delay(10000);
                    var afterTts = await mina.GetPlayStatusAsync(d.Did);
                    W($"  after tts status={afterTts?.Status} title={afterTts?.Title}  {mina.LastError}");
                    continue;
                }
                if (act == "play-text")
                {
                    W($"  act=play-text  miot play-text text=播放音乐");
                    try
                    {
                        var playSiid = d.TextDirectiveSiid;
                        var playAiid = d.TextDirectiveAiid == 4 ? 3 : 1; // LX06 5/1，L15A 7/3
                        await client.RunActionWithParamsAsync(d.TargetDid, playSiid, playAiid, new object[] { "播放音乐" });
                        W("  play-text ok");
                    }
                    catch (Exception ex)
                    {
                        W($"  play-text failed: {ex.Message}");
                    }
                    await Task.Delay(6000);
                    var afterPlayText = await mina.GetPlayStatusAsync(d.Did);
                    W($"  after play-text status={afterPlayText?.Status} title={afterPlayText?.Title}  {mina.LastError}");
                    continue;
                }
                if (act == "directive-now")
                {
                    W($"  act=directive-now  miot={d.TextDirectiveSiid}/{d.TextDirectiveAiid} text=现在几点了");
                    try
                    {
                        await client.SendTextDirectiveAsync(d.TargetDid, d.TextDirectiveSiid, d.TextDirectiveAiid, "现在几点了");
                        W("  text directive ok");
                    }
                    catch (Exception ex)
                    {
                        W($"  text directive failed: {ex.Message}");
                    }
                    continue;
                }
                if (act == "directive")
                {
                    W($"  act=directive  miot={d.TextDirectiveSiid}/{d.TextDirectiveAiid} text=播放音乐");
                    try
                    {
                        await client.SendTextDirectiveAsync(d.TargetDid, d.TextDirectiveSiid, d.TextDirectiveAiid, "播放音乐");
                        W("  text directive ok");
                    }
                    catch (Exception ex)
                    {
                        W($"  text directive failed: {ex.Message}");
                    }
                    await Task.Delay(6000);
                    var afterDirective = await mina.GetPlayStatusAsync(d.Did);
                    W($"  after directive status={afterDirective?.Status} position={afterDirective?.PositionMs}ms title={afterDirective?.Title}  {mina.LastError}");
                    continue;
                }
                if (act == "radio")
                {
                    var (rsiid, raiid) = d.Model switch
                    {
                        "xiaomi.wifispeaker.l15a" => (7, 2),
                        "xiaomi.wifispeaker.lx06" => (5, 4),
                        "xiaomi.wifispeaker.x6a" => (7, 2),
                        _ => (0, 0),
                    };
                    W($"  act=radio  play-radio={rsiid}/{raiid}");
                    try
                    {
                        await client.RunActionAsync(d.TargetDid, rsiid, raiid);
                        W("  play-radio ok");
                    }
                    catch (Exception ex)
                    {
                        W($"  play-radio failed: {ex.Message}");
                    }
                    await Task.Delay(6000);
                    var afterRadio = await mina.GetPlayStatusAsync(d.Did);
                    W($"  after radio status={afterRadio?.Status} position={afterRadio?.PositionMs}ms title={afterRadio?.Title}  {mina.LastError}");
                    continue;
                }
                if (act == "volume")
                {
                    W($"  act=volume  miot={d.SpeakerVolumeSiid}/{d.SpeakerVolumePiid} value={status.Volume}");
                    try
                    {
                        await client.SetSpeakerVolumeAsync(d.TargetDid, d.SpeakerVolumeSiid, d.SpeakerVolumePiid, status.Volume);
                        W("  miot volume ok");
                    }
                    catch (Exception ex)
                    {
                        W($"  miot volume failed: {ex.Message}");
                        var vok = await mina.SetVolumeAsync(d.Did, status.Volume);
                        W($"  mina player_set_volume={vok}  {mina.LastError}");
                    }
                    await Task.Delay(1000);
                    var afterVolume = await mina.GetPlayStatusAsync(d.Did);
                    W($"  after volume status={afterVolume?.Status} volume={afterVolume?.Volume}");
                    continue;
                }
                var (siid, aiid, label) = act switch
                {
                    "play" => (d.PlaySiid, d.PlayAiid, "播放"),
                    "pause" => (d.PauseSiid, d.PauseAiid, "暂停"),
                    "previous" => (d.PreviousSiid, d.PreviousAiid, "上一首"),
                    "next" => (d.NextSiid, d.NextAiid, "下一首"),
                    _ => (0, 0, act),
                };
                W($"  act={act}  miot={siid}/{aiid}");
                if (siid > 0)
                {
                    try
                    {
                        await client.RunActionAsync(d.TargetDid, siid, aiid);
                        W("  miot action ok");
                    }
                    catch (Exception ex)
                    {
                        W($"  miot action failed: {ex.Message}");
                    }
                }
                else if (d.HasTextDirective)
                {
                    try
                    {
                        await client.SendTextDirectiveAsync(d.TargetDid, d.TextDirectiveSiid, d.TextDirectiveAiid, label);
                        W("  text directive ok");
                    }
                    catch (Exception ex)
                    {
                        W($"  text directive failed: {ex.Message}");
                    }
                }
                else
                {
                    W("  !! 没有 MIoT 动作也没有文本指令");
                }

                if (act is "play" or "pause" or "previous" or "next")
                {
                    var ok = await mina.PlayOperationAsync(d.Did, act);
                    W($"  mina play_operation {act}={ok}  {mina.LastError}");
                }
                await Task.Delay(1500);
                var afterAct = await mina.GetPlayStatusAsync(d.Did);
                if (afterAct is null) W($"  after act read failed: {mina.LastError}");
                else W($"  after act status={afterAct.Status} position={afterAct.PositionMs}ms title={afterAct.Title}");
                if (!status.HasTrack)
                {
                    W("  （这台音箱当前没有曲目上下文）");
                    if (!string.IsNullOrWhiteSpace(mina.LastRawInfo))
                        W($"  raw={mina.LastRawInfo}");
                }
                continue;
            }
            if (!status.HasTrack)
            {
                W("  （这台音箱当前没有曲目上下文）");
                if (!string.IsNullOrWhiteSpace(mina.LastRawInfo))
                    W($"  raw={mina.LastRawInfo}");
                continue;
            }

            W($"  title={status.Title}");
            W($"  artist={status.Artist}");
            W($"  album={status.Album}");
            W($"  duration={status.DurationMs}ms  position={status.PositionMs}ms");
            W($"  cp_origin={status.CpOrigin}  audio_id={status.AudioId}");
            W($"  cover={status.CoverUrl}");
            W($"  track_ids={status.TrackIds.Count}  [{string.Join(",", status.TrackIds)}]");

            if (playFirst && status.Status == 2)
            {
                if (d.PlaySiid > 0)
                    await client.RunActionAsync(d.TargetDid, d.PlaySiid, d.PlayAiid);
                else if (d.TogglePlaySiid > 0)
                    await client.RunActionAsync(d.TargetDid, d.TogglePlaySiid, d.TogglePlayAiid);
                else if (d.HasTextDirective)
                    await client.SendTextDirectiveAsync(d.TargetDid, d.TextDirectiveSiid, d.TextDirectiveAiid, "继续播放");
                else
                {
                    W("  !! MIoT 没有播放动作，改走小爱 player_play_operation");
                    var pok = await mina.PlayOperationAsync(d.Did, "play");
                    W($"  play={pok}  {mina.LastError}");
                }
                W("  → 已下发播放，等 1.5s");
                await Task.Delay(1500);
                var played = await mina.GetPlayStatusAsync(d.Did);
                if (played is not null)
                    W($"  after play status={played.Status} position={played.PositionMs}ms");
            }

            if (playIndex.HasValue)
            {
                var idx = playIndex.Value;
                W($"  play_index={idx} (当前 audio_id 在 track_list 的序号={status.TrackIds.ToList().IndexOf(status.AudioId)})");
                bool pok;
                if (idx == 0)
                {
                    // 固件对 index=0 直接回 101；先选第 2 首，再用 previous 退回首首
                    pok = await mina.PlayIndexAsync(d.Did, 1);
                    W($"  play_index_first_via_second={pok}  {mina.LastError}");
                    if (pok)
                    {
                        await Task.Delay(350);
                        var prev = await mina.PlayOperationAsync(d.Did, "previous");
                        W($"  previous_after_index={prev}  {mina.LastError}");
                    }
                }
                else
                {
                    pok = await mina.PlayIndexAsync(d.Did, idx);
                    W($"  play_index={pok}  {mina.LastError}");
                }
                if (pok)
                {
                    var pop = await mina.PlayOperationAsync(d.Did, "play");
                    W($"  play_after_index={pop}  {mina.LastError}");
                }
                await Task.Delay(1800);
                var after = await mina.GetPlayStatusAsync(d.Did);
                if (after is null)
                    W($"  after play_index=(失败) {mina.LastError}");
                else
                    W($"  after play_index status={after.Status} title={after.Title} artist={after.Artist} audio_id={after.AudioId} position={after.PositionMs}ms");
            }

            if (playlist)
            {
                foreach (var method in new[] { "player_get_latest_playlist", "player_get_context" })
                {
                    var raw = await mina.GetUbusInfoRawAsync(d.Did, method);
                    W($"  {method}={raw ?? ("(失败) " + (mina.LastError ?? "未知原因"))}");
                }
                if (status.TrackIds.Count > 0)
                {
                    var songs = await mina.GetSongInfosAsync(d.Did, status.TrackIds);
                    W($"  queue_info={songs.Count}/{status.TrackIds.Count}");
                    foreach (var id in status.TrackIds.Take(6))
                    {
                        var info = songs.GetValueOrDefault(id);
                        W($"    {id}  {info?.Title ?? "(无)"} / {info?.Artist ?? ""}");
                    }
                }
            }

            if (seekMs.HasValue)
            {
                var media = string.IsNullOrWhiteSpace(seekMedia) ? "app_android" : seekMedia;
                W($"  → 尝试跳转到 {seekMs.Value}ms  media={media}");
                var ok = await mina.SetPositionAsync(d.Did, seekMs.Value, media);
                W($"  seek={ok}  {mina.LastError}");
                await Task.Delay(1600);
                var after = await mina.GetPlayStatusAsync(d.Did);
                if (after is not null)
                    W($"  after position={after.PositionMs}ms  status={after.Status}");
            }
        }

        W("");
        W("判定口径：title/artist/album 有值即表示小爱云端回了曲目基础信息；status=1 播放 / 2 暂停 / 0、3 空闲。");
        Flush();
        Console.WriteLine($"已写出：{outPath}");
    }
}
